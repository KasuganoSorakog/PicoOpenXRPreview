using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using UnityEditor;
using UnityEditor.XR.Management;
using UnityEditor.XR.OpenXR;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR.Management;
using UnityEngine.XR.Hands.OpenXR;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.Features.Interactions;
using Debug = UnityEngine.Debug;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    internal enum PicoPreviewCheckState
    {
        Pass,
        Warning,
        Error
    }

    internal sealed class PicoPreviewCheck
    {
        internal PicoPreviewCheck(string name, PicoPreviewCheckState state, string detail)
        {
            Name = name;
            State = state;
            Detail = detail;
        }

        internal string Name { get; }
        internal PicoPreviewCheckState State { get; }
        internal string Detail { get; }
    }

    internal sealed class PicoPreviewReport
    {
        internal PicoPreviewReport(List<PicoPreviewCheck> checks)
        {
            Checks = checks;
        }

        internal IReadOnlyList<PicoPreviewCheck> Checks { get; }
        internal bool HasErrors => Checks.Any(check => check.State == PicoPreviewCheckState.Error);
        internal int WarningCount => Checks.Count(check => check.State == PicoPreviewCheckState.Warning);

        internal string BlockingSummary()
        {
            return string.Join(
                "\n",
                Checks.Where(check => check.State == PicoPreviewCheckState.Error)
                    .Select(check => $"- {check.Name}: {check.Detail}"));
        }

        public override string ToString()
        {
            var builder = new StringBuilder();
            builder.AppendLine("PICO OpenXR Preview diagnostics");
            builder.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            foreach (PicoPreviewCheck check in Checks)
            {
                builder.AppendLine($"[{check.State}] {check.Name}: {check.Detail}");
            }

            return builder.ToString();
        }
    }

    internal static class PicoOpenXRPreviewDiagnostics
    {
        private const string LivePreviewLoaderType = "Unity.XR.PICO.LivePreview.PXR_PTLoader";
        private const uint ErrorInsufficientBuffer = 122;
        private const int AddressFamilyInterNetwork = 2;
        private const int TcpTableOwnerPidListener = 3;
        private const int PdcLogReadBufferBytes = 16 * 1024;
        private const int PdcLogPartialLineMaxChars = 16 * 1024;
        private static string cachedPdcLogPath;
        private static DateTime cachedPdcLogCreationTimeUtc;
        private static DateTime cachedPdcLogLastWriteTimeUtc;
        private static long cachedPdcLogReadOffset;
        private static string cachedPdcPartialLine = string.Empty;
        private static PdcDeviceLogAccumulator cachedPdcAccumulator;
        private static PdcDeviceState cachedPdcDeviceState;
        private static bool hasCachedPdcDeviceState;
        private static readonly string[] LegacyModuleNames =
        {
            "PxrLivePreview.dll",
            "ps_driver_runtime.dll"
        };

        internal static PicoPreviewReport Evaluate(bool refreshDiscovery = false)
        {
            if (refreshDiscovery)
            {
                PicoOpenXRPreviewSettings.InvalidateDiscoveryCache();
            }

            var checks = new List<PicoPreviewCheck>();
            if (!PicoOpenXRPreviewSettings.Enabled)
            {
                checks.Add(Pass(
                    "PICO OpenXR Preview",
                    "Disabled for this project on this computer. Normal Editor Play Mode is not intercepted."));
                return new PicoPreviewReport(checks);
            }

            CheckStandaloneLoader(checks);
            CheckOpenXRFeatures(checks);
            CheckOpenXRValidation(checks);
            CheckActiveRuntime(checks);
            CheckStreamingService(checks);
            CheckStreamWatchdog(checks);
            CheckStreamingAudio(checks);
            CheckPdcAndHeadset(checks);
            CheckGraphicsApi(checks);
            CheckLegacyModules(checks);
            return new PicoPreviewReport(checks);
        }

        private static void CheckStandaloneLoader(List<PicoPreviewCheck> checks)
        {
            var settings = XRGeneralSettingsPerBuildTarget.XRGeneralSettingsForBuildTarget(
                BuildTargetGroup.Standalone);
            IReadOnlyList<XRLoader> loaders = settings?.Manager?.activeLoaders;
            if (loaders == null)
            {
                checks.Add(Error("Standalone XR Loader", "Standalone XR settings are missing."));
                return;
            }

            bool hasOpenXR = loaders.Any(loader => loader is OpenXRLoader);
            bool hasLivePreview = loaders.Any(loader => loader != null &&
                string.Equals(loader.GetType().FullName, LivePreviewLoaderType, StringComparison.Ordinal));
            string names = loaders.Count == 0
                ? "none"
                : string.Join(", ", loaders.Where(loader => loader != null).Select(loader => loader.GetType().Name));

            if (!hasOpenXR || hasLivePreview)
            {
                checks.Add(Error("Standalone XR Loader", $"Assigned loaders: {names}."));
                return;
            }

            checks.Add(Pass("Standalone XR Loader", $"OpenXRLoader is active; assigned loaders: {names}."));
        }

        private static void CheckOpenXRFeatures(List<PicoPreviewCheck> checks)
        {
            OpenXRSettings settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            if (settings == null)
            {
                checks.Add(Error("Standalone OpenXR Features", "OpenXR Settings are missing."));
                return;
            }

            string[] requiredControllerIds =
            {
                Pico4StreamingControllerProfile.FeatureId,
                Pico4UltraStreamingControllerProfile.FeatureId,
                OculusTouchControllerProfile.featureId,
                KHRSimpleControllerProfile.featureId
            };
            var missing = requiredControllerIds.Where(id =>
            {
                OpenXRFeature feature = FeatureHelpers.GetFeatureWithIdForBuildTarget(
                    BuildTargetGroup.Standalone,
                    id);
                return feature == null || !feature.enabled;
            }).ToList();

            // XR Hands 1.5.0 reuses this feature ID for MicrosoftHandInteraction,
            // so type lookup is required to select the actual joint-tracking subsystem.
            HandTracking handTracking = settings.GetFeature<HandTracking>();
            if (handTracking == null || !handTracking.enabled)
            {
                missing.Add(typeof(HandTracking).FullName);
            }

            MicrosoftHandInteraction microsoftHandInteraction =
                settings.GetFeature<MicrosoftHandInteraction>();
            bool microsoftHandInteractionEnabled =
                microsoftHandInteraction != null && microsoftHandInteraction.enabled;
            string[] forbiddenFeatureIds =
            {
                PicoOpenXRPreviewSettings.UnityMockRuntimeFeatureId,
                PicoOpenXRPreviewSettings.UnityMockInteractionFeatureId,
                PicoOpenXRPreviewSettings.ViveMockRuntimeFeatureId
            };
            string[] enabledMockFeatures = forbiddenFeatureIds
                .Select(id => FeatureHelpers.GetFeatureWithIdForBuildTarget(BuildTargetGroup.Standalone, id))
                .Where(feature => feature != null && feature.enabled)
                .Select(feature => feature.name)
                .ToArray();
            if (missing.Count > 0 || microsoftHandInteractionEnabled || enabledMockFeatures.Length > 0)
            {
                var problems = new List<string>();
                if (missing.Count > 0)
                {
                    problems.Add("Required OpenXR features are disabled: " + string.Join(", ", missing));
                }

                if (microsoftHandInteractionEnabled)
                {
                    problems.Add(
                        "Microsoft Hand Interaction must be disabled for the PICO preview runtime");
                }

                if (enabledMockFeatures.Length > 0)
                {
                    problems.Add(
                        "Mock Runtime features must be disabled: " + string.Join(", ", enabledMockFeatures));
                }

                checks.Add(Error(
                    "Standalone OpenXR Features",
                    string.Join(" | ", problems)));
                return;
            }

            checks.Add(Pass(
                "Standalone OpenXR Features",
                "PICO 4, PICO 4 Ultra, Oculus Touch, KHR Simple and XR Hands are enabled; " +
                "Microsoft Hand Interaction and Mock Runtime features are disabled."));
        }

        private static void CheckOpenXRValidation(List<PicoPreviewCheck> checks)
        {
            var issues = new List<OpenXRFeature.ValidationRule>();
            try
            {
                OpenXRProjectValidation.GetCurrentValidationIssues(issues, BuildTargetGroup.Standalone);
            }
            catch (Exception exception)
            {
                checks.Add(Warning("OpenXR Validation", exception.GetBaseException().Message));
                return;
            }

            OpenXRFeature.ValidationRule[] blocking = issues.Where(issue => issue.error).ToArray();
            if (blocking.Length > 0)
            {
                checks.Add(Error(
                    "OpenXR Validation",
                    string.Join(" | ", blocking.Select(issue => issue.message))));
                return;
            }

            if (issues.Count > 0)
            {
                checks.Add(Warning(
                    "OpenXR Validation",
                    string.Join(" | ", issues.Select(issue => issue.message))));
                return;
            }

            checks.Add(Pass("OpenXR Validation", "No Standalone validation issues."));
        }

        private static void CheckActiveRuntime(List<PicoPreviewCheck> checks)
        {
            PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePreviewManifest();
            if (!resolution.HasPath)
            {
                checks.Add(Error(
                    "PICO Preview Runtime",
                    (resolution.Detail ?? "Automatic discovery did not find a Preview Runtime.") +
                    " Select picopreview-openxr.json in the Status window."));
                return;
            }

            if (!PicoOpenXRPreviewSettings.TryValidatePreviewManifest(
                    resolution.Path,
                    out string manifestPath,
                    out string runtimeName,
                    out string runtimeLibrary,
                    out string validationError))
            {
                checks.Add(Error(
                    "PICO Preview Runtime",
                    $"{validationError} Source: {resolution.Source}."));
                return;
            }

            string processOverride = Environment.GetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                EnvironmentVariableTarget.Process);
            bool processOverrideApplied = PathsEqual(processOverride, manifestPath);
            if (!processOverrideApplied)
            {
                checks.Add(Error(
                    "PICO Preview Runtime",
                    $"The Preview Runtime was resolved but is not active in this Unity Editor process. " +
                    $"Resolved '{manifestPath}', process XR_RUNTIME_JSON is '{processOverride ?? "none"}'."));
                return;
            }

            string registryManifestPath = PicoOpenXRPreviewSettings.GetSystemActiveRuntimePath();
            checks.Add(Pass(
                "PICO Preview Runtime",
                $"{runtimeName} -> {runtimeLibrary} via {resolution.Source}. " +
                "The process-only override remains active while PICO Preview is enabled. " +
                $"System default remains {registryManifestPath ?? "none"}."));
        }

        private static void CheckStreamingService(List<PicoPreviewCheck> checks)
        {
            int port = PicoOpenXRPreviewSettings.StreamingServicePort;
            int[] psServerProcessIds = GetProcessIds("ps_server");
            bool processRunning = psServerProcessIds.Length > 0;

            if (!TryGetTcpListenerOwners(port, out int[] listenerProcessIds, out string listenerError))
            {
                checks.Add(Error(
                    "PICO Streaming Service",
                    $"Could not inspect the owner of health-check port {port}: {listenerError}"));
                return;
            }

            if (listenerProcessIds.Length == 0)
            {
                checks.Add(Error(
                    "PICO Streaming Service",
                    $"ps_server running={processRunning}, but no process listens on 127.0.0.1:{port}."));
                return;
            }

            int[] matchingProcessIds = listenerProcessIds
                .Where(processId => IsProcessNamed(processId, "ps_server"))
                .ToArray();
            processRunning |= matchingProcessIds.Length > 0;
            if (matchingProcessIds.Length == 0)
            {
                checks.Add(Error(
                    "PICO Streaming Service",
                    $"Port {port} is owned by PID(s) {string.Join(", ", listenerProcessIds)}, " +
                    $"but none of those listener processes is named ps_server. " +
                    $"Enumerated ps_server PID(s): {string.Join(", ", psServerProcessIds)}."));
                return;
            }

            checks.Add(Pass(
                "PICO Streaming Service",
                $"ps_server PID(s) {string.Join(", ", matchingProcessIds)} own health-check port " +
                $"127.0.0.1:{port}."));
        }

        private static void CheckStreamWatchdog(List<PicoPreviewCheck> checks)
        {
            if (!PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
            {
                checks.Add(Pass(
                    "PICO Stream Watchdog",
                    "Disabled. No Streaming Service log is monitored during Play Mode."));
                return;
            }

            PicoPreviewPathResolution log = PicoOpenXRPreviewSettings.ResolveStreamingServiceLog();
            if (!log.HasPath)
            {
                checks.Add(Warning(
                    "PICO Stream Watchdog",
                    (log.Detail ?? "ps_server.log was not discovered.") +
                    " Streaming can still start, but media-session failures cannot be detected automatically."));
                return;
            }

            checks.Add(Pass(
                "PICO Stream Watchdog",
                $"Startup monitoring will read only appended data from {log.Path} via {log.Source}. " +
                (PicoOpenXRPreviewSettings.MonitorStreamDisconnects
                    ? "Low-frequency disconnect monitoring will remain active during Play Mode."
                    : "Monitoring will stop and release its file handle after both eye streams produce a first frame.")));
        }

        private static void CheckStreamingAudio(List<PicoPreviewCheck> checks)
        {
            if (!PicoOpenXRPreviewAudioRouter.TryGetPicoSpeakerDetail(out string detail))
            {
                checks.Add(Error("PICO Streaming Audio", detail));
                return;
            }

            checks.Add(Pass(
                "PICO Streaming Audio",
                detail + ". Play Mode will route Windows audio to this endpoint and restore the previous defaults on Stop."));
        }

        private static void CheckPdcAndHeadset(List<PicoPreviewCheck> checks)
        {
            bool pdcRunning = IsProcessRunning("PICO Developer Center");
            PicoPreviewPathResolution pdcResolution = PicoOpenXRPreviewSettings.ResolvePdcExecutable();
            if (PicoOpenXRPreviewSettings.IsValidPdcExecutable(pdcResolution.Path, out string pdcError))
            {
                checks.Add(Pass(
                    "PICO Developer Center Path",
                    $"{pdcResolution.Path} via {pdcResolution.Source}."));
            }
            else
            {
                checks.Add(Warning(
                    "PICO Developer Center Path",
                    pdcResolution.HasPath
                        ? pdcError
                        : (pdcResolution.Detail ?? "PDC executable was not discovered.")));
            }

            PdcDeviceState state = ReadLatestPdcDeviceState();
            if (!pdcRunning)
            {
                checks.Add(Error("PICO Developer Center", "PDC is not running."));
                return;
            }

            if (!state.Connected || !state.HubReady)
            {
                checks.Add(Error(
                    "PICO Headset",
                    string.IsNullOrWhiteSpace(state.Detail)
                        ? "PDC is running, but no ready headset was found in the latest log."
                        : state.Detail));
                return;
            }

            if (state.ScreenAwake == false)
            {
                checks.Add(Error(
                    "PICO Headset",
                    "The headset screen is off. Wake or wear the headset, wait for PDC to reconnect, then enter Play Mode."));
                return;
            }

            checks.Add(Pass("PICO Headset", state.Detail));
        }

        private static void CheckGraphicsApi(List<PicoPreviewCheck> checks)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                checks.Add(Error(
                    "Editor Graphics API",
                    $"Expected Direct3D11, current API is {SystemInfo.graphicsDeviceType}."));
                return;
            }

            checks.Add(Pass("Editor Graphics API", "Direct3D11."));
        }

        private static void CheckLegacyModules(List<PicoPreviewCheck> checks)
        {
            try
            {
                using Process process = Process.GetCurrentProcess();
                string[] loadedLegacyModules = process.Modules.Cast<ProcessModule>()
                    .Select(module => module.ModuleName)
                    .Where(name => LegacyModuleNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                if (loadedLegacyModules.Length > 0)
                {
                    checks.Add(Error(
                        "Legacy Live Preview Modules",
                        "Restart Unity before testing; still loaded: " + string.Join(", ", loadedLegacyModules)));
                    return;
                }

                checks.Add(Pass("Legacy Live Preview Modules", "PxrLivePreview and ps_driver_runtime are not loaded."));
            }
            catch (Exception exception)
            {
                checks.Add(Warning("Legacy Live Preview Modules", exception.GetBaseException().Message));
            }
        }

        private static bool IsProcessRunning(string processName)
        {
            try
            {
                Process[] processes = Process.GetProcessesByName(processName);
                try
                {
                    return processes.Length > 0;
                }
                finally
                {
                    foreach (Process process in processes)
                    {
                        try
                        {
                            process.Dispose();
                        }
                        catch
                        {
                            // Process existence is independent of access to its protected handle.
                        }
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsProcessNamed(int processId, string expectedName)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (!process.HasExited && string.Equals(
                        process.ProcessName,
                        expectedName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Protected service processes are resolved through the process snapshot below.
            }

            return TryGetSnapshotProcessName(processId, out string processName) &&
                string.Equals(processName, expectedName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryGetSnapshotProcessName(int processId, out string processName)
        {
            processName = null;
            IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == InvalidHandleValue)
            {
                return false;
            }

            try
            {
                var entry = new ProcessEntry32
                {
                    Size = (uint)Marshal.SizeOf<ProcessEntry32>()
                };
                if (!Process32First(snapshot, ref entry))
                {
                    return false;
                }

                do
                {
                    if (entry.ProcessId != processId)
                    {
                        continue;
                    }

                    processName = Path.GetFileNameWithoutExtension(entry.ExecutableFile);
                    return !string.IsNullOrWhiteSpace(processName);
                }
                while (Process32Next(snapshot, ref entry));

                return false;
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        private static int[] GetProcessIds(string processName)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                return Array.Empty<int>();
            }

            try
            {
                return processes.Select(process => process.Id).Distinct().ToArray();
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }
        }

        private const uint Th32csSnapProcess = 0x00000002;
        private static readonly IntPtr InvalidHandleValue = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            internal uint Size;
            private uint usageCount;
            internal int ProcessId;
            private IntPtr defaultHeapId;
            private uint moduleId;
            private uint threadCount;
            private uint parentProcessId;
            private int basePriority;
            private uint flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            internal string ExecutableFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        private static bool TryGetTcpListenerOwners(int port, out int[] processIds, out string error)
        {
            processIds = Array.Empty<int>();
            int bufferSize = 0;
            uint result = GetExtendedTcpTable(
                IntPtr.Zero,
                ref bufferSize,
                false,
                AddressFamilyInterNetwork,
                TcpTableOwnerPidListener,
                0);
            if (result != ErrorInsufficientBuffer || bufferSize <= 0)
            {
                error = $"GetExtendedTcpTable size query failed with Win32 code {result}.";
                return false;
            }

            IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                result = GetExtendedTcpTable(
                    buffer,
                    ref bufferSize,
                    false,
                    AddressFamilyInterNetwork,
                    TcpTableOwnerPidListener,
                    0);
                if (result != 0)
                {
                    error = $"GetExtendedTcpTable failed with Win32 code {result}.";
                    return false;
                }

                int rowCount = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
                IntPtr rowPointer = IntPtr.Add(buffer, sizeof(uint));
                var owners = new HashSet<int>();
                for (int index = 0; index < rowCount; index++)
                {
                    MibTcpRowOwnerPid row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPointer);
                    int localPort = unchecked((ushort)IPAddress.NetworkToHostOrder(unchecked((short)row.localPort)));
                    if (localPort == port)
                    {
                        owners.Add(unchecked((int)row.owningProcessId));
                    }

                    rowPointer = IntPtr.Add(rowPointer, rowSize);
                }

                processIds = owners.OrderBy(id => id).ToArray();
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.GetBaseException().Message;
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        private static bool PathsEqual(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            {
                return string.IsNullOrWhiteSpace(left) && string.IsNullOrWhiteSpace(right);
            }

            try
            {
                return string.Equals(
                    Path.GetFullPath(left),
                    Path.GetFullPath(right),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static PdcDeviceState ReadLatestPdcDeviceState()
        {
            string logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PICO Developer Center",
                "logs");
            if (!Directory.Exists(logDirectory))
            {
                return new PdcDeviceState(false, false, null, "PDC log directory was not found.");
            }

            try
            {
                FileInfo logFile = new DirectoryInfo(logDirectory).GetFiles("pdc-common.*.log")
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (logFile == null)
                {
                    return new PdcDeviceState(false, false, null, "No PDC common log was found.");
                }

                logFile.Refresh();
                string logPath = logFile.FullName;
                bool sameFile = string.Equals(
                        cachedPdcLogPath,
                        logPath,
                        StringComparison.OrdinalIgnoreCase) &&
                    cachedPdcLogCreationTimeUtc == logFile.CreationTimeUtc;
                if (hasCachedPdcDeviceState && sameFile &&
                    cachedPdcLogReadOffset == logFile.Length &&
                    cachedPdcLogLastWriteTimeUtc == logFile.LastWriteTimeUtc)
                {
                    return cachedPdcDeviceState;
                }

                using var stream = new FileStream(
                    logPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                long streamLength = stream.Length;
                bool canReadIncrementally = hasCachedPdcDeviceState &&
                    sameFile &&
                    cachedPdcLogReadOffset <= streamLength &&
                    streamLength > cachedPdcLogReadOffset;
                long readOffset = canReadIncrementally
                    ? cachedPdcLogReadOffset
                    : 0L;
                if (!canReadIncrementally)
                {
                    // The connection event may be much older than the latest log tail. Scan a new
                    // or replaced file exactly once, then consume only appended bytes thereafter.
                    cachedPdcAccumulator = new PdcDeviceLogAccumulator();
                    cachedPdcPartialLine = string.Empty;
                }

                stream.Position = readOffset;
                byte[] readBuffer = new byte[PdcLogReadBufferBytes];
                char[] charBuffer = new char[Encoding.UTF8.GetMaxCharCount(PdcLogReadBufferBytes)];
                Decoder decoder = Encoding.UTF8.GetDecoder();
                while (stream.Position < streamLength)
                {
                    int bytesRequested = (int)Math.Min(
                        readBuffer.Length,
                        streamLength - stream.Position);
                    int read = stream.Read(readBuffer, 0, bytesRequested);
                    if (read <= 0)
                    {
                        break;
                    }

                    bool flushDecoder = stream.Position >= streamLength;
                    int charsDecoded = decoder.GetChars(
                        readBuffer,
                        0,
                        read,
                        charBuffer,
                        0,
                        flushDecoder);
                    ProcessPdcLogText(new string(charBuffer, 0, charsDecoded));
                }

                cachedPdcLogPath = logPath;
                cachedPdcLogCreationTimeUtc = logFile.CreationTimeUtc;
                cachedPdcLogReadOffset = stream.Position;
                logFile.Refresh();
                cachedPdcLogLastWriteTimeUtc = logFile.LastWriteTimeUtc;
                cachedPdcDeviceState = cachedPdcAccumulator.ToDeviceState(
                    Path.GetFileName(logPath));
                hasCachedPdcDeviceState = true;
                return cachedPdcDeviceState;
            }
            catch (Exception exception)
            {
                return new PdcDeviceState(false, false, null, exception.GetBaseException().Message);
            }
        }

        private static void ProcessPdcLogText(string text)
        {
            string combined = string.IsNullOrEmpty(cachedPdcPartialLine)
                ? text
                : cachedPdcPartialLine + text;
            int lineStart = 0;
            while (lineStart < combined.Length)
            {
                int lineBreak = combined.IndexOf('\n', lineStart);
                if (lineBreak < 0)
                {
                    break;
                }

                cachedPdcAccumulator.ProcessLine(
                    combined.Substring(lineStart, lineBreak - lineStart).TrimEnd('\r'));
                lineStart = lineBreak + 1;
            }

            cachedPdcPartialLine = lineStart < combined.Length
                ? combined.Substring(lineStart)
                : string.Empty;
            if (cachedPdcPartialLine.Length > PdcLogPartialLineMaxChars)
            {
                cachedPdcPartialLine = cachedPdcPartialLine.Substring(
                    cachedPdcPartialLine.Length - PdcLogPartialLineMaxChars);
            }
        }

        private static PicoPreviewCheck Pass(string name, string detail)
        {
            return new PicoPreviewCheck(name, PicoPreviewCheckState.Pass, detail);
        }

        private static PicoPreviewCheck Warning(string name, string detail)
        {
            return new PicoPreviewCheck(name, PicoPreviewCheckState.Warning, detail);
        }

        private static PicoPreviewCheck Error(string name, string detail)
        {
            return new PicoPreviewCheck(name, PicoPreviewCheckState.Error, detail);
        }

        internal readonly struct PdcDeviceState
        {
            internal PdcDeviceState(bool connected, bool hubReady, bool? screenAwake, string detail)
            {
                Connected = connected;
                HubReady = hubReady;
                ScreenAwake = screenAwake;
                Detail = detail;
            }

            internal bool Connected { get; }
            internal bool HubReady { get; }
            internal bool? ScreenAwake { get; }
            internal string Detail { get; }
        }

        internal sealed class PdcDeviceLogAccumulator
        {
            private const int DetailLineMaxChars = 2048;
            private string currentDeviceId;
            private string latestDeviceLine;
            private bool latestHubReady;
            private bool? screenAwake;
            private bool usbConnected;
            private bool networkConnected;
            private bool unknownConnection;

            internal void ProcessLine(string line)
            {
                string selectedDeviceId = ExtractValueAfterMarker(
                    line,
                    "current connect deviceId",
                    stopAtComma: false);
                if (!string.IsNullOrWhiteSpace(selectedDeviceId))
                {
                    SelectDevice(selectedDeviceId);
                }

                // Newer PDC builds log key=value events, e.g.
                // "[StreamingService] Device connected deviceId=PA94... name=... connectionType=1".
                bool keyValueConnected = line.IndexOf(
                        "Device connected deviceId=",
                        StringComparison.OrdinalIgnoreCase) >= 0;
                bool keyValueDisconnected = line.IndexOf(
                        "Device disconnected deviceId=",
                        StringComparison.OrdinalIgnoreCase) >= 0;
                if (keyValueConnected || keyValueDisconnected)
                {
                    string eventDeviceId = ExtractKeyValue(line, "deviceId");
                    if (ShouldProcessDeviceEvent(eventDeviceId))
                    {
                        latestDeviceLine = LimitDetailLine(line);
                        SetConnectionState(
                            ConnectionKindFromCode(ExtractKeyValue(line, "connectionType")),
                            keyValueConnected);

                        if (!HasConnection)
                        {
                            latestHubReady = false;
                            screenAwake = null;
                        }
                    }
                }

                bool connectedEvent = line.IndexOf(
                        "deviceConnected",
                        StringComparison.OrdinalIgnoreCase) >= 0;
                bool disconnectedEvent = line.IndexOf(
                        "deviceDisconnected",
                        StringComparison.OrdinalIgnoreCase) >= 0;
                if (connectedEvent || disconnectedEvent)
                {
                    string marker = connectedEvent ? "deviceConnected" : "deviceDisconnected";
                    string eventDeviceId = ExtractValueAfterMarker(line, marker, stopAtComma: true);
                    if (ShouldProcessDeviceEvent(eventDeviceId))
                    {
                        latestDeviceLine = LimitDetailLine(line);
                        SetConnectionState(
                            ExtractConnectionKind(line, connectedEvent),
                            connectedEvent);

                        if (!HasConnection)
                        {
                            latestHubReady = false;
                            screenAwake = null;
                        }
                    }
                }

                if (line.IndexOf(
                        "HubServiceStateUpdatedCallback",
                        StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    latestHubReady = line.TrimEnd().EndsWith(": 2", StringComparison.Ordinal);
                }

                if (line.IndexOf("screen_status_on", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    screenAwake = true;
                }
                else if (line.IndexOf("screen_status_off", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    screenAwake = false;
                }
            }

            internal PdcDeviceState ToDeviceState(string logFileName)
            {
                bool connected = latestDeviceLine != null && HasConnection;
                bool hubReady = connected && latestHubReady;
                string detail = latestDeviceLine == null
                    ? $"No headset event in {logFileName}."
                    : latestDeviceLine +
                        (screenAwake.HasValue
                            ? $" Headset screen={(screenAwake.Value ? "on" : "off")}."
                            : string.Empty);
                return new PdcDeviceState(connected, hubReady, screenAwake, detail);
            }

            private bool HasConnection => usbConnected || networkConnected || unknownConnection;

            private void SelectDevice(string deviceId)
            {
                if (string.Equals(currentDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                currentDeviceId = deviceId;
                latestDeviceLine = null;
                latestHubReady = false;
                screenAwake = null;
                usbConnected = false;
                networkConnected = false;
                unknownConnection = false;
            }

            private bool ShouldProcessDeviceEvent(string deviceId)
            {
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    return true;
                }

                if (string.IsNullOrWhiteSpace(currentDeviceId))
                {
                    currentDeviceId = deviceId;
                    return true;
                }

                return string.Equals(currentDeviceId, deviceId, StringComparison.OrdinalIgnoreCase);
            }

            private void SetConnectionState(PdcConnectionKind kind, bool connected)
            {
                switch (kind)
                {
                    case PdcConnectionKind.Usb:
                        usbConnected = connected;
                        break;
                    case PdcConnectionKind.Network:
                        networkConnected = connected;
                        break;
                    default:
                        unknownConnection = connected;
                        if (!connected)
                        {
                            usbConnected = false;
                            networkConnected = false;
                        }

                        break;
                }
            }

            private static PdcConnectionKind ExtractConnectionKind(string line, bool connectedEvent)
            {
                string[] parts = line.Split(',');
                if (connectedEvent && parts.Length > 0)
                {
                    string transport = parts[parts.Length - 1].Trim();
                    if (string.Equals(transport, "usb", StringComparison.OrdinalIgnoreCase))
                    {
                        return PdcConnectionKind.Usb;
                    }

                    if (string.Equals(transport, "net", StringComparison.OrdinalIgnoreCase))
                    {
                        return PdcConnectionKind.Network;
                    }
                }

                if (!connectedEvent && parts.Length >= 3)
                {
                    string transportCode = parts[parts.Length - 2].Trim();
                    if (string.Equals(transportCode, "1", StringComparison.Ordinal))
                    {
                        return PdcConnectionKind.Usb;
                    }

                    if (string.Equals(transportCode, "0", StringComparison.Ordinal))
                    {
                        return PdcConnectionKind.Network;
                    }
                }

                return PdcConnectionKind.Unknown;
            }

            private static PdcConnectionKind ConnectionKindFromCode(string code)
            {
                if (string.Equals(code, "1", StringComparison.Ordinal))
                {
                    return PdcConnectionKind.Usb;
                }

                if (string.Equals(code, "0", StringComparison.Ordinal))
                {
                    return PdcConnectionKind.Network;
                }

                return PdcConnectionKind.Unknown;
            }

            private static string ExtractKeyValue(string line, string key)
            {
                string token = key + "=";
                int searchFrom = 0;
                while (searchFrom < line.Length)
                {
                    int index = line.IndexOf(token, searchFrom, StringComparison.OrdinalIgnoreCase);
                    if (index < 0)
                    {
                        return null;
                    }

                    if (index == 0 || char.IsWhiteSpace(line[index - 1]))
                    {
                        int valueStart = index + token.Length;
                        int valueEnd = valueStart;
                        while (valueEnd < line.Length && !char.IsWhiteSpace(line[valueEnd]))
                        {
                            valueEnd++;
                        }

                        string value = line.Substring(valueStart, valueEnd - valueStart).Trim();
                        return string.IsNullOrWhiteSpace(value) || value == "-" ? null : value;
                    }

                    searchFrom = index + token.Length;
                }

                return null;
            }

            private static string ExtractValueAfterMarker(
                string line,
                string marker,
                bool stopAtComma)
            {
                int markerIndex = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (markerIndex < 0)
                {
                    return null;
                }

                int valueStart = line.IndexOf(':', markerIndex + marker.Length);
                if (valueStart < 0 || valueStart + 1 >= line.Length)
                {
                    return null;
                }

                valueStart++;
                int valueEnd = stopAtComma ? line.IndexOf(',', valueStart) : line.Length;
                if (valueEnd < 0)
                {
                    valueEnd = line.Length;
                }

                string value = line.Substring(valueStart, valueEnd - valueStart).Trim();
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }

            private static string LimitDetailLine(string line)
            {
                string value = line?.Trim() ?? string.Empty;
                return value.Length <= DetailLineMaxChars
                    ? value
                    : value.Substring(0, DetailLineMaxChars) + "...";
            }

            private enum PdcConnectionKind
            {
                Unknown,
                Network,
                Usb
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MibTcpRowOwnerPid
        {
            public uint state;
            public uint localAddress;
            public uint localPort;
            public uint remoteAddress;
            public uint remotePort;
            public uint owningProcessId;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(
            IntPtr tcpTable,
            ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order,
            int ipVersion,
            int tableClass,
            uint reserved);
    }
}
