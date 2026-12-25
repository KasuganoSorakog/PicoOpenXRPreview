using System;
using UnityEditor;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    [InitializeOnLoad]
    internal static class PicoOpenXRRuntimeOverride
    {
        internal const string EnvironmentVariableName = "XR_RUNTIME_JSON";

        private const string OriginalRuntimeSessionKey =
            "SoraTools.PicoOpenXRPreview.RuntimeOverride.Original.v2";
        private const string HadOriginalRuntimeSessionKey =
            "SoraTools.PicoOpenXRPreview.RuntimeOverride.HadOriginal.v2";
        private const string AppliedRuntimeSessionKey =
            "SoraTools.PicoOpenXRPreview.RuntimeOverride.Applied.v2";

        private static string originalProcessRuntime;
        private static string appliedProcessRuntime;
        private static bool ownsProcessOverride;

        static PicoOpenXRRuntimeOverride()
        {
            RecoverOwnershipState();
            PicoOpenXRPreviewSettings.Changed -= OnSettingsChanged;
            PicoOpenXRPreviewSettings.Changed += OnSettingsChanged;
            EditorApplication.quitting -= RestoreProcessOverride;
            EditorApplication.quitting += RestoreProcessOverride;
            ApplyForCurrentSettings();
            EditorApplication.delayCall += ApplyForCurrentSettings;
        }

        internal static bool TryApplyForPlay(out string error)
        {
            if (!PicoOpenXRPreviewSettings.Enabled)
            {
                error = "PICO OpenXR Editor Preview is disabled.";
                return false;
            }

            PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePreviewManifest();
            if (!resolution.HasPath)
            {
                error = resolution.Detail ?? "PICO Preview Runtime could not be discovered.";
                return false;
            }

            if (!PicoOpenXRPreviewSettings.TryValidatePreviewManifest(
                    resolution.Path,
                    out string manifestPath,
                    out _,
                    out _,
                    out error))
            {
                return false;
            }

            string currentRuntime = GetProcessRuntime();
            if (ownsProcessOverride)
            {
                if (PathsEqual(currentRuntime, appliedProcessRuntime))
                {
                    if (PathsEqual(appliedProcessRuntime, manifestPath))
                    {
                        error = null;
                        return true;
                    }

                    RestoreProcessOverride();
                    currentRuntime = GetProcessRuntime();
                }
                else
                {
                    // Another integration replaced the variable while Preview owned it.
                    // Preserve that external value as the new value to restore later.
                    ClearOwnership();
                }
            }

            originalProcessRuntime = currentRuntime;
            try
            {
                Environment.SetEnvironmentVariable(
                    EnvironmentVariableName,
                    manifestPath,
                    EnvironmentVariableTarget.Process);
                string appliedValue = GetProcessRuntime();
                if (!PathsEqual(appliedValue, manifestPath))
                {
                    error = $"Unity did not apply the process XR_RUNTIME_JSON. Expected '{manifestPath}', " +
                        $"current '{appliedValue ?? "none"}'.";
                    RestoreOriginalValueDirectly();
                    ClearOwnership();
                    return false;
                }

                appliedProcessRuntime = manifestPath;
                ownsProcessOverride = true;
                SaveOwnershipState();
                error = null;
                return true;
            }
            catch (Exception exception)
            {
                error = exception.GetBaseException().Message;
                RestoreOriginalValueDirectly();
                ClearOwnership();
                return false;
            }
        }

        internal static void RestoreProcessOverride()
        {
            if (!ownsProcessOverride)
            {
                ClearOwnership();
                return;
            }

            string currentRuntime = GetProcessRuntime();
            if (PathsEqual(currentRuntime, appliedProcessRuntime))
            {
                RestoreOriginalValueDirectly();
            }

            ClearOwnership();
            PicoOpenXRPreviewSettings.InvalidateDiscoveryCache();
        }

        internal static bool IsOwnedProcessOverride(string path)
        {
            return ownsProcessOverride && PathsEqual(path, appliedProcessRuntime);
        }

        internal static void RestoreOverrideForChildProcess(
            System.Diagnostics.ProcessStartInfo startInfo)
        {
            if (startInfo == null)
            {
                throw new ArgumentNullException(nameof(startInfo));
            }

            if (!ownsProcessOverride)
            {
                return;
            }

            if (originalProcessRuntime == null)
            {
                startInfo.EnvironmentVariables.Remove(EnvironmentVariableName);
                return;
            }

            startInfo.EnvironmentVariables[EnvironmentVariableName] = originalProcessRuntime;
        }

        private static void OnSettingsChanged()
        {
            if (!PicoOpenXRPreviewSettings.Enabled)
            {
                RestoreProcessOverride();
                return;
            }

            // Resolve automatic discovery without treating our previous value as an external candidate.
            RestoreProcessOverride();
            ApplyForCurrentSettings();
        }

        private static void ApplyForCurrentSettings()
        {
            if (!PicoOpenXRPreviewSettings.Enabled)
            {
                RestoreProcessOverride();
                return;
            }

            TryApplyForPlay(out _);
        }

        private static void RecoverOwnershipState()
        {
            string applied = SessionState.GetString(AppliedRuntimeSessionKey, string.Empty);
            if (string.IsNullOrWhiteSpace(applied))
            {
                return;
            }

            string currentRuntime = GetProcessRuntime();
            if (!PathsEqual(currentRuntime, applied))
            {
                ClearOwnershipState();
                return;
            }

            ownsProcessOverride = true;
            appliedProcessRuntime = applied;
            originalProcessRuntime = SessionState.GetBool(HadOriginalRuntimeSessionKey, false)
                ? SessionState.GetString(OriginalRuntimeSessionKey, string.Empty)
                : null;
        }

        private static void SaveOwnershipState()
        {
            SessionState.SetBool(HadOriginalRuntimeSessionKey, originalProcessRuntime != null);
            SessionState.SetString(OriginalRuntimeSessionKey, originalProcessRuntime ?? string.Empty);
            SessionState.SetString(AppliedRuntimeSessionKey, appliedProcessRuntime ?? string.Empty);
        }

        private static void ClearOwnershipState()
        {
            SessionState.EraseBool(HadOriginalRuntimeSessionKey);
            SessionState.EraseString(OriginalRuntimeSessionKey);
            SessionState.EraseString(AppliedRuntimeSessionKey);
        }

        private static void ClearOwnership()
        {
            ownsProcessOverride = false;
            appliedProcessRuntime = null;
            originalProcessRuntime = null;
            ClearOwnershipState();
        }

        private static void RestoreOriginalValueDirectly()
        {
            try
            {
                Environment.SetEnvironmentVariable(
                    EnvironmentVariableName,
                    originalProcessRuntime,
                    EnvironmentVariableTarget.Process);
            }
            catch
            {
                // The process is shutting down or reloading; no system-wide runtime was modified.
            }
        }

        private static string GetProcessRuntime()
        {
            return Environment.GetEnvironmentVariable(
                EnvironmentVariableName,
                EnvironmentVariableTarget.Process);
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
                    System.IO.Path.GetFullPath(left),
                    System.IO.Path.GetFullPath(right),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
