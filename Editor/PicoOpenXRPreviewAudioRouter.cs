using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEditor;
using UnityEngine;
using Process = System.Diagnostics.Process;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    [InitializeOnLoad]
    internal static class PicoOpenXRPreviewAudioRouter
    {
        private const string SessionStateKey = "SoraTools.PicoOpenXRPreview.AudioRouteState.v1";
        private const string PersistentStateKeyPrefix = "SoraTools.PicoOpenXRPreview.AudioRouteState.v1.";
        private const string GlobalRecoveryStateKey =
            "SoraTools.PicoOpenXRPreview.AudioRouteState.Global.v2";
        private const string AudioRouteMutexName =
            @"Local\SoraTools.PicoOpenXRPreview.AudioRoute.v2";
        private const uint DeviceStateActive = 0x00000001;
        private const int StgmRead = 0;

        private static readonly PropertyKey DeviceFriendlyNameKey = new PropertyKey(
            new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            14);
        private static readonly Guid MMDeviceEnumeratorClassId =
            new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid PolicyConfigClientClassId =
            new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");

        static PicoOpenXRPreviewAudioRouter()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            PicoOpenXRPreviewSettings.Changed -= OnSettingsChanged;
            PicoOpenXRPreviewSettings.Changed += OnSettingsChanged;
            EditorApplication.quitting -= OnEditorQuitting;
            EditorApplication.quitting += OnEditorQuitting;
            EditorApplication.delayCall += RecoverInterruptedRoute;
        }

        internal static bool TryGetPicoSpeakerDetail(out string detail)
        {
            try
            {
                AudioRouteState routeState = LoadRouteState();
                if (IsOwnedByAnotherRunningEditor(routeState))
                {
                    detail = $"Windows streaming audio is already owned by Unity process " +
                        $"{routeState.ownerProcessId} ({routeState.ownerProjectName ?? "another project"}).";
                    return false;
                }

                AudioEndpoint endpoint = FindPicoSpeakerEndpoint();
                detail = $"{endpoint.Name} ({endpoint.Id})";
                return true;
            }
            catch (Exception exception)
            {
                detail = exception.GetBaseException().Message;
                return false;
            }
        }

        internal static bool TryPrepareForPlay(out string error)
        {
            if (!PicoOpenXRPreviewSettings.Enabled)
            {
                error = "PICO OpenXR Editor Preview is disabled.";
                return false;
            }

            if (!TryRouteToPico(out error))
            {
                return false;
            }

            // If another Play callback cancels the transition, restore on the next Editor tick.
            EditorApplication.delayCall += RestoreIfPlayTransitionWasCancelled;
            return true;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                return;
            }

            if (state == PlayModeStateChange.EnteredEditMode)
            {
                RestoreRouteWithLogging("leaving Play Mode");
            }
        }

        private static bool TryRouteToPico(out string error)
        {
            AudioRouteState state = null;
            string operation = "finding the PICO streaming speaker";
            if (!TryEnterAudioRouteTransaction(out Mutex transaction, out error))
            {
                return false;
            }

            try
            {
                state = LoadRouteState();
                if (IsOwnedByAnotherRunningEditor(state))
                {
                    error = $"Unity process {state.ownerProcessId} " +
                        $"({state.ownerProjectName ?? "another project"}) already owns the Windows streaming audio route.";
                    return false;
                }

                if (state != null && !IsOwnedByCurrentEditor(state))
                {
                    operation = "recovering a stale Windows audio route";
                    if (!TryRestoreRouteCore(state, out string staleRestoreError))
                    {
                        error = staleRestoreError;
                        return false;
                    }

                    state = null;
                }

                AudioEndpoint picoEndpoint = FindPicoSpeakerEndpoint();
                if (state == null)
                {
                    operation = "saving the current Windows default audio endpoints";
                    state = CaptureCurrentRoute(picoEndpoint.Id);
                    SaveRouteState(state);
                }
                else
                {
                    state.picoEndpointId = picoEndpoint.Id;
                    SaveRouteState(state);
                }

                operation = "routing the Console audio role";
                SetAndVerifyDefaultEndpoint(picoEndpoint.Id, AudioRole.Console);
                operation = "routing the Multimedia audio role";
                SetAndVerifyDefaultEndpoint(picoEndpoint.Id, AudioRole.Multimedia);
                operation = "routing the Communications audio role";
                SetAndVerifyDefaultEndpoint(picoEndpoint.Id, AudioRole.Communications);
                RestartUnityAudio("switching to the PICO streaming speaker");

                Debug.Log(
                    $"[PICO OpenXR Preview] Audio routed to {picoEndpoint.Name} for " +
                    "Console, Multimedia and Communications. The previous defaults will be restored after Play Mode.");
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                string routeError = $"Failed while {operation}: {exception.GetBaseException().Message}";
                if (state != null && !TryRestoreRouteCore(state, out string restoreError))
                {
                    error = routeError + " Automatic rollback also failed: " + restoreError;
                    return false;
                }

                error = routeError;
                return false;
            }
            finally
            {
                ExitAudioRouteTransaction(transaction);
            }
        }

        private static AudioRouteState CaptureCurrentRoute(string picoEndpointId)
        {
            using Process currentProcess = Process.GetCurrentProcess();
            return new AudioRouteState
            {
                consoleEndpointId = GetDefaultEndpointId(AudioRole.Console),
                multimediaEndpointId = GetDefaultEndpointId(AudioRole.Multimedia),
                communicationsEndpointId = GetDefaultEndpointId(AudioRole.Communications),
                picoEndpointId = picoEndpointId,
                ownerProcessId = currentProcess.Id,
                ownerProcessStartTimeUtcTicks = currentProcess.StartTime.ToUniversalTime().Ticks,
                ownerProjectName = Path.GetFileName(Path.GetDirectoryName(Application.dataPath)),
                ownerStateKey = GetPersistentStateKey()
            };
        }

        private static void RestoreIfPlayTransitionWasCancelled()
        {
            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                RestoreRouteWithLogging("a cancelled Play Mode transition");
            }
        }

        private static void RecoverInterruptedRoute()
        {
            AudioRouteState state = LoadRouteState();
            if (state == null || IsOwnedByAnotherRunningEditor(state))
            {
                return;
            }

            if ((EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode) &&
                IsOwnedByCurrentEditor(state))
            {
                return;
            }

            RestoreRouteWithLogging("recovering an interrupted Unity session");
        }

        private static void OnEditorQuitting()
        {
            RestoreRouteWithLogging("Unity Editor shutdown");
        }

        private static void OnSettingsChanged()
        {
            if (!PicoOpenXRPreviewSettings.Enabled ||
                (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode))
            {
                RestoreRouteWithLogging("PICO Preview settings changing");
            }
        }

        private static void RestoreRouteWithLogging(string reason)
        {
            AudioRouteState state = LoadRouteState();
            if (state == null || IsOwnedByAnotherRunningEditor(state))
            {
                return;
            }

            if (!TryEnterAudioRouteTransaction(out Mutex transaction, out string transactionError))
            {
                Debug.LogError(
                    $"[PICO OpenXR Preview] Failed to restore Windows audio after {reason}: {transactionError} " +
                    "The saved recovery point was retained and Unity will retry on the next Editor start.");
                return;
            }

            try
            {
                state = LoadRouteState();
                if (state == null || IsOwnedByAnotherRunningEditor(state))
                {
                    return;
                }

                if (!TryRestoreRouteCore(state, out string error))
                {
                    Debug.LogError(
                        $"[PICO OpenXR Preview] Failed to restore Windows audio after {reason}: {error} " +
                        "The saved recovery point was retained and Unity will retry on the next Editor start.");
                    return;
                }

                Debug.Log($"[PICO OpenXR Preview] Restored the Windows audio defaults after {reason}.");
            }
            finally
            {
                ExitAudioRouteTransaction(transaction);
            }
        }

        private static bool TryRestoreRouteCore(AudioRouteState state, out string error)
        {
            var failures = new List<string>();
            RestoreRole(state.consoleEndpointId, AudioRole.Console, failures);
            RestoreRole(state.multimediaEndpointId, AudioRole.Multimedia, failures);
            RestoreRole(state.communicationsEndpointId, AudioRole.Communications, failures);

            if (failures.Count > 0)
            {
                error = string.Join(" | ", failures);
                return false;
            }

            ClearRouteState(state);
            RestartUnityAudio("restoring the previous Windows audio device");
            error = null;
            return true;
        }

        private static void RestoreRole(string endpointId, AudioRole role, List<string> failures)
        {
            if (string.IsNullOrWhiteSpace(endpointId))
            {
                failures.Add($"No saved endpoint exists for {role}.");
                return;
            }

            try
            {
                SetAndVerifyDefaultEndpoint(endpointId, role);
            }
            catch (Exception exception)
            {
                failures.Add($"{role}: {exception.GetBaseException().Message}");
            }
        }

        private static void RestartUnityAudio(string operation)
        {
            try
            {
                AudioConfiguration configuration = AudioSettings.GetConfiguration();
                if (!AudioSettings.Reset(configuration))
                {
                    Debug.LogWarning($"[PICO OpenXR Preview] Unity audio reset returned false while {operation}.");
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    $"[PICO OpenXR Preview] Unity audio reset failed while {operation}: " +
                    exception.GetBaseException().Message);
            }
        }

        private static AudioEndpoint FindPicoSpeakerEndpoint()
        {
            string speakerName = PicoOpenXRPreviewSettings.StreamingSpeakerName;
            IMMDeviceEnumerator enumerator = null;
            IMMDeviceCollection collection = null;
            var exactMatches = new List<AudioEndpoint>();
            var partialMatches = new List<AudioEndpoint>();

            try
            {
                enumerator = CreateComObject<IMMDeviceEnumerator>(
                    MMDeviceEnumeratorClassId,
                    "Windows Core Audio device enumerator");
                Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(
                    AudioDataFlow.Render,
                    DeviceStateActive,
                    out collection));
                Marshal.ThrowExceptionForHR(collection.GetCount(out uint count));

                for (uint index = 0; index < count; index++)
                {
                    IMMDevice device = null;
                    try
                    {
                        Marshal.ThrowExceptionForHR(collection.Item(index, out device));
                        string id = GetDeviceId(device);
                        string name = GetDeviceFriendlyName(device);
                        if (string.Equals(name, speakerName, StringComparison.OrdinalIgnoreCase))
                        {
                            exactMatches.Add(new AudioEndpoint(id, name));
                        }
                        else if (!string.IsNullOrWhiteSpace(name) &&
                            name.IndexOf(speakerName, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            partialMatches.Add(new AudioEndpoint(id, name));
                        }
                    }
                    finally
                    {
                        ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                ReleaseComObject(collection);
                ReleaseComObject(enumerator);
            }

            if (exactMatches.Count == 1)
            {
                return exactMatches[0];
            }

            if (exactMatches.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Multiple active playback endpoints exactly named '{speakerName}' were found. " +
                    "Disable stale duplicate devices first.");
            }

            if (partialMatches.Count == 0)
            {
                throw new InvalidOperationException(
                    $"The active Windows playback endpoint '{speakerName}' was not found. " +
                    "Select the correct endpoint name in the Status window or repair PICO Streaming Service.");
            }

            if (partialMatches.Count > 1)
            {
                throw new InvalidOperationException(
                    $"Multiple active playback endpoints contain '{speakerName}'. " +
                    "Enter an exact endpoint name or disable stale duplicate devices.");
            }

            return partialMatches[0];
        }

        private static string GetDefaultEndpointId(AudioRole role)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            try
            {
                enumerator = CreateComObject<IMMDeviceEnumerator>(
                    MMDeviceEnumeratorClassId,
                    "Windows Core Audio device enumerator");
                Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(
                    AudioDataFlow.Render,
                    role,
                    out device));
                return GetDeviceId(device);
            }
            finally
            {
                ReleaseComObject(device);
                ReleaseComObject(enumerator);
            }
        }

        private static string GetDeviceId(IMMDevice device)
        {
            Marshal.ThrowExceptionForHR(device.GetId(out string id));
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new InvalidOperationException("Windows returned an empty audio endpoint ID.");
            }

            return id;
        }

        private static string GetDeviceFriendlyName(IMMDevice device)
        {
            IPropertyStore propertyStore = null;
            PropVariant value = default;
            try
            {
                Marshal.ThrowExceptionForHR(device.OpenPropertyStore(StgmRead, out propertyStore));
                PropertyKey key = DeviceFriendlyNameKey;
                Marshal.ThrowExceptionForHR(propertyStore.GetValue(ref key, out value));
                return value.GetString();
            }
            finally
            {
                value.Clear();
                ReleaseComObject(propertyStore);
            }
        }

        private static void SetAndVerifyDefaultEndpoint(string endpointId, AudioRole role)
        {
            IPolicyConfig policyConfig = null;
            try
            {
                policyConfig = CreateComObject<IPolicyConfig>(
                    PolicyConfigClientClassId,
                    "Windows audio policy client");
                Marshal.ThrowExceptionForHR(policyConfig.SetDefaultEndpoint(endpointId, role));
            }
            finally
            {
                ReleaseComObject(policyConfig);
            }

            string currentEndpointId = GetDefaultEndpointId(role);
            if (!string.Equals(currentEndpointId, endpointId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Windows did not apply the requested {role} audio endpoint. " +
                    $"Expected '{endpointId}', current '{currentEndpointId}'.");
            }
        }

        private static AudioRouteState LoadRouteState()
        {
            string json = EditorPrefs.GetString(GlobalRecoveryStateKey, string.Empty);
            if (string.IsNullOrWhiteSpace(json))
            {
                json = SessionState.GetString(SessionStateKey, string.Empty);
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                json = EditorPrefs.GetString(GetPersistentStateKey(), string.Empty);
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                return JsonUtility.FromJson<AudioRouteState>(json);
            }
            catch (Exception exception)
            {
                Debug.LogError(
                    "[PICO OpenXR Preview] The saved audio recovery point is invalid: " +
                    exception.GetBaseException().Message);
                return null;
            }
        }

        private static void SaveRouteState(AudioRouteState state)
        {
            using Process currentProcess = Process.GetCurrentProcess();
            state.ownerProcessId = currentProcess.Id;
            state.ownerProcessStartTimeUtcTicks = currentProcess.StartTime.ToUniversalTime().Ticks;
            state.ownerProjectName = Path.GetFileName(Path.GetDirectoryName(Application.dataPath));
            state.ownerStateKey = GetPersistentStateKey();
            string json = JsonUtility.ToJson(state);
            SessionState.SetString(SessionStateKey, json);
            EditorPrefs.SetString(state.ownerStateKey, json);
            EditorPrefs.SetString(GlobalRecoveryStateKey, json);
        }

        private static void ClearRouteState(AudioRouteState state)
        {
            SessionState.EraseString(SessionStateKey);
            EditorPrefs.DeleteKey(GetPersistentStateKey());
            if (!string.IsNullOrWhiteSpace(state?.ownerStateKey))
            {
                EditorPrefs.DeleteKey(state.ownerStateKey);
            }

            EditorPrefs.DeleteKey(GlobalRecoveryStateKey);
        }

        private static string GetPersistentStateKey()
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offsetBasis;
            string projectPath = Application.dataPath.ToUpperInvariant();
            foreach (char character in projectPath)
            {
                hash ^= character;
                hash *= prime;
            }

            return PersistentStateKeyPrefix + hash.ToString("X16");
        }

        private static bool IsOwnedByAnotherRunningEditor(AudioRouteState state)
        {
            using Process currentProcess = Process.GetCurrentProcess();
            return state != null &&
                state.ownerProcessId > 0 &&
                state.ownerProcessId != currentProcess.Id &&
                IsMatchingUnityProcess(
                    state.ownerProcessId,
                    state.ownerProcessStartTimeUtcTicks,
                    allowLegacyIdentity: true);
        }

        private static bool IsOwnedByCurrentEditor(AudioRouteState state)
        {
            if (state == null || state.ownerProcessStartTimeUtcTicks <= 0)
            {
                return false;
            }

            using Process currentProcess = Process.GetCurrentProcess();
            return state.ownerProcessId == currentProcess.Id &&
                state.ownerProcessStartTimeUtcTicks == currentProcess.StartTime.ToUniversalTime().Ticks;
        }

        internal static bool IsMatchingUnityProcess(
            int processId,
            long processStartTimeUtcTicks,
            bool allowLegacyIdentity = false)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (process.HasExited ||
                    !string.Equals(process.ProcessName, "Unity", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return processStartTimeUtcTicks <= 0
                    ? allowLegacyIdentity
                    : process.StartTime.ToUniversalTime().Ticks == processStartTimeUtcTicks;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryEnterAudioRouteTransaction(out Mutex transaction, out string error)
        {
            transaction = null;
            bool acquired = false;
            try
            {
                transaction = new Mutex(false, AudioRouteMutexName);
                try
                {
                    acquired = transaction.WaitOne(500);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                {
                    transaction.Dispose();
                    transaction = null;
                    error = "Another Unity Editor is updating the Windows audio route. Retry Play Mode.";
                    return false;
                }

                error = null;
                return true;
            }
            catch (Exception exception)
            {
                if (acquired)
                {
                    try
                    {
                        transaction?.ReleaseMutex();
                    }
                    catch
                    {
                        // Ignore cleanup errors while reporting the original transaction failure.
                    }
                }

                transaction?.Dispose();
                transaction = null;
                error = exception.GetBaseException().Message;
                return false;
            }
        }

        private static void ExitAudioRouteTransaction(Mutex transaction)
        {
            if (transaction == null)
            {
                return;
            }

            try
            {
                transaction.ReleaseMutex();
            }
            catch
            {
                // The transaction is best-effort during Editor shutdown.
            }
            finally
            {
                transaction.Dispose();
            }
        }

        private static void ReleaseComObject(object value)
        {
            if (value != null && Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }

        private static TInterface CreateComObject<TInterface>(Guid classId, string description)
            where TInterface : class
        {
            object instance;
            try
            {
                Type comType = Type.GetTypeFromCLSID(classId, true);
                instance = Activator.CreateInstance(comType);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Failed to create the {description}: {exception.GetBaseException().Message}",
                    exception);
            }

            if (instance is TInterface result)
            {
                return result;
            }

            ReleaseComObject(instance);
            throw new InvalidCastException(
                $"{description} does not expose the expected {typeof(TInterface).Name} interface.");
        }

        [Serializable]
        private sealed class AudioRouteState
        {
            public string consoleEndpointId;
            public string multimediaEndpointId;
            public string communicationsEndpointId;
            public string picoEndpointId;
            public int ownerProcessId;
            public long ownerProcessStartTimeUtcTicks;
            public string ownerProjectName;
            public string ownerStateKey;
        }

        private sealed class AudioEndpoint
        {
            internal AudioEndpoint(string id, string name)
            {
                Id = id;
                Name = name;
            }

            internal string Id { get; }
            internal string Name { get; }
        }

        private enum AudioDataFlow
        {
            Render = 0,
            Capture = 1,
            All = 2
        }

        private enum AudioRole
        {
            Console = 0,
            Multimedia = 1,
            Communications = 2
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            internal PropertyKey(Guid formatId, uint propertyId)
            {
                FormatId = formatId;
                PropertyId = propertyId;
            }

            private Guid FormatId;
            private uint PropertyId;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct PropVariant
        {
            [FieldOffset(0)]
            private ushort valueType;

            [FieldOffset(8)]
            private IntPtr pointerValue;

            internal string GetString()
            {
                const ushort VariantTypeBStr = 8;
                const ushort VariantTypeLpStr = 30;
                const ushort VariantTypeLpWStr = 31;

                if (pointerValue == IntPtr.Zero)
                {
                    return null;
                }

                switch (valueType)
                {
                    case VariantTypeBStr:
                        return Marshal.PtrToStringBSTR(pointerValue);
                    case VariantTypeLpStr:
                        return Marshal.PtrToStringAnsi(pointerValue);
                    case VariantTypeLpWStr:
                        return Marshal.PtrToStringUni(pointerValue);
                    default:
                        return null;
                }
            }

            internal void Clear()
            {
                if (valueType != 0)
                {
                    PropVariantClear(ref this);
                }
            }
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(AudioDataFlow dataFlow, uint stateMask, out IMMDeviceCollection devices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(AudioDataFlow dataFlow, AudioRole role, out IMMDevice device);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr client);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr client);
        }

        [ComImport]
        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint count);

            [PreserveSig]
            int Item(uint index, out IMMDevice device);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid interfaceId, uint classContext, IntPtr activationParameters, out IntPtr instance);

            [PreserveSig]
            int OpenPropertyStore(int accessMode, out IPropertyStore properties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

            [PreserveSig]
            int GetState(out uint state);
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint propertyCount);

            [PreserveSig]
            int GetAt(uint propertyIndex, out PropertyKey key);

            [PreserveSig]
            int GetValue(ref PropertyKey key, out PropVariant value);

            [PreserveSig]
            int SetValue(ref PropertyKey key, ref PropVariant value);

            [PreserveSig]
            int Commit();
        }

        [ComImport]
        [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            [PreserveSig]
            int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr format);

            [PreserveSig]
            int GetDeviceFormat(
                [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
                [MarshalAs(UnmanagedType.Bool)] bool defaultFormat,
                IntPtr format);

            [PreserveSig]
            int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string deviceId);

            [PreserveSig]
            int SetDeviceFormat(
                [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
                IntPtr endpointFormat,
                IntPtr mixFormat);

            [PreserveSig]
            int GetProcessingPeriod(
                [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
                [MarshalAs(UnmanagedType.Bool)] bool defaultPeriod,
                IntPtr defaultPeriodValue,
                IntPtr minimumPeriodValue);

            [PreserveSig]
            int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr period);

            [PreserveSig]
            int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr mode);

            [PreserveSig]
            int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string deviceId, IntPtr mode);

            [PreserveSig]
            int GetPropertyValue(
                [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
                ref PropertyKey key,
                out PropVariant value);

            [PreserveSig]
            int SetPropertyValue(
                [MarshalAs(UnmanagedType.LPWStr)] string deviceId,
                ref PropertyKey key,
                ref PropVariant value);

            [PreserveSig]
            int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, AudioRole role);

            [PreserveSig]
            int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
        }

        [DllImport("ole32.dll")]
        private static extern int PropVariantClear(ref PropVariant value);
    }
}
