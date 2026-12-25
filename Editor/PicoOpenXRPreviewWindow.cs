using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    internal sealed class PicoOpenXRPreviewWindow : EditorWindow
    {
        private const string MenuPath = "SoraTools/PICO OpenXR Preview";
        private PicoPreviewReport report;
        private Vector2 scrollPosition;
        private DateTime reportGeneratedAt;
        private double nextLiveStatusCheckAt;
        private int liveStatusFingerprint = int.MinValue;
        private PicoPreviewPathResolution runtimeResolution;
        private PicoPreviewPathResolution pdcResolution;
        private PicoPreviewPathResolution streamingLogResolution;
        private GUIStyle wrappedMiniLabel;

        [MenuItem(MenuPath)]
        internal static void ShowWindow()
        {
            var window = GetWindow<PicoOpenXRPreviewWindow>();
            window.titleContent = new GUIContent("PICO OpenXR Preview");
            window.minSize = new Vector2(760f, 560f);
            window.Show();
        }

        private void OnEnable()
        {
            wrappedMiniLabel = null;
            Refresh();
        }

        private void OnInspectorUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextLiveStatusCheckAt)
            {
                return;
            }

            nextLiveStatusCheckAt = now + 0.5d;
            if (!PicoOpenXRPreviewSettings.Enabled &&
                !PicoOpenXRPreviewStreamWatchdog.HasPendingCleanupEvidence)
            {
                return;
            }

            int fingerprint = GetLiveStatusFingerprint();
            if (fingerprint != liveStatusFingerprint)
            {
                liveStatusFingerprint = fingerprint;
                Repaint();
            }
        }

        private void OnGUI()
        {
            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("PICO OpenXR Editor Preview", EditorStyles.boldLabel);

            bool settingsChanged = DrawMachineSettings();
            if (settingsChanged)
            {
                Refresh();
            }

            EditorGUILayout.Space(8f);

            if (report == null)
            {
                Refresh();
            }

            DrawLiveStatus();
            EditorGUILayout.Space(6f);

            bool enabled = PicoOpenXRPreviewSettings.Enabled;
            MessageType summaryType = !enabled
                ? MessageType.Info
                : report.HasErrors
                    ? MessageType.Error
                    : report.WarningCount > 0
                        ? MessageType.Warning
                        : MessageType.Info;
            string summary = !enabled
                ? "PICO OpenXR editor streaming is disabled on this computer for this project."
                : report.HasErrors
                    ? "Not ready. Resolve every error before entering Play Mode."
                    : report.WarningCount > 0
                        ? "Core OpenXR configuration is ready. Review warnings before streaming."
                        : "Ready for PICO OpenXR editor streaming.";
            EditorGUILayout.HelpBox(summary, summaryType);

            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Refresh", GUILayout.Width(100f)))
                {
                    Refresh();
                }

                if (GUILayout.Button("Apply Configuration", GUILayout.Width(150f)))
                {
                    PicoOpenXRPreviewConfigurator.ApplyRecommendedConfiguration();
                    Refresh();
                }

                if (GUILayout.Button("Open PDC", GUILayout.Width(100f)))
                {
                    OpenPdc();
                }

                if (GUILayout.Button("Copy Report", GUILayout.Width(110f)))
                {
                    EditorGUIUtility.systemCopyBuffer = BuildCopyReport();
                }
            }

            EditorGUILayout.Space(6f);
            scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);
            foreach (PicoPreviewCheck check in report.Checks)
            {
                MessageType type = check.State == PicoPreviewCheckState.Error
                    ? MessageType.Error
                    : check.State == PicoPreviewCheckState.Warning
                        ? MessageType.Warning
                        : MessageType.Info;
                EditorGUILayout.HelpBox($"{check.Name}\n{check.Detail}", type);
            }
            EditorGUILayout.EndScrollView();
        }

        private void Refresh()
        {
            if (!EditorApplication.isPlayingOrWillChangePlaymode &&
                PicoOpenXRPreviewStreamWatchdog.HasPendingCleanupEvidence)
            {
                PicoOpenXRPreviewStreamWatchdog.TryConfirmPreviousCleanup(out _);
            }

            report = PicoOpenXRPreviewDiagnostics.Evaluate(true);
            runtimeResolution = PicoOpenXRPreviewSettings.ResolvePreviewManifest();
            pdcResolution = PicoOpenXRPreviewSettings.ResolvePdcExecutable();
            streamingLogResolution = PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled
                ? PicoOpenXRPreviewSettings.ResolveStreamingServiceLog()
                : default;
            reportGeneratedAt = DateTime.Now;
            liveStatusFingerprint = GetLiveStatusFingerprint();
            Repaint();
        }

        private static int GetLiveStatusFingerprint()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) + PicoOpenXRPreviewSettings.Enabled.GetHashCode();
                hash = (hash * 31) + PicoOpenXRPreviewStreamWatchdog.HealthState.GetHashCode();
                hash = (hash * 31) + (PicoOpenXRPreviewStreamWatchdog.StatusDetail?.GetHashCode() ?? 0);
                hash = (hash * 31) + PicoOpenXRPreviewStreamWatchdog.IsMonitoring.GetHashCode();
                hash = (hash * 31) + PicoOpenXRPreviewStreamWatchdog.HasOpenLogHandle.GetHashCode();
                hash = (hash * 31) + PicoOpenXRPreviewStreamWatchdog.ManagedBufferBytes;
                hash = (hash * 31) +
                    (PicoOpenXRPreviewStreamWatchdog.ActiveSessionId?.GetHashCode() ?? 0);
                hash = (hash * 31) +
                    (PicoOpenXRPreviewStreamWatchdog.PendingCleanupSessionId?.GetHashCode() ?? 0);
                return hash;
            }
        }

        private void DrawLiveStatus()
        {
            EditorGUILayout.LabelField("Live Streaming Status", EditorStyles.boldLabel);
            bool enabled = PicoOpenXRPreviewSettings.Enabled;
            PicoStreamHealthState state = PicoOpenXRPreviewStreamWatchdog.HealthState;
            string headline;
            string detail;
            MessageType messageType;

            if (!enabled)
            {
                headline = "DISABLED";
                detail = "Normal Editor Play Mode is not intercepted.";
                messageType = MessageType.Info;
            }
            else if (report != null && report.HasErrors)
            {
                headline = "BLOCKED - PREFLIGHT ERRORS";
                detail = report.BlockingSummary();
                messageType = MessageType.Error;
            }
            else if (!PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
            {
                headline = "READY - WATCHDOG DISABLED";
                detail = "Preflight is ready, but automatic media-session health monitoring is disabled.";
                messageType = MessageType.Warning;
            }
            else
            {
                GetLiveStatePresentation(state, out headline, out detail, out messageType);
            }

            EditorGUILayout.HelpBox(headline + "\n" + detail, messageType);
            if (PicoOpenXRPreviewStreamWatchdog.HasPendingCleanupEvidence &&
                !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Clear Stale Cleanup Gate", GUILayout.Width(185f)))
                    {
                        bool confirmed = EditorUtility.DisplayDialog(
                            "Clear PICO cleanup gate?",
                            "Use this only after PDC/Streaming Service has been restarted or you " +
                            "have otherwise confirmed that the previous media session no longer exists.",
                            "Clear Gate",
                            "Cancel");
                        if (confirmed)
                        {
                            PicoOpenXRPreviewStreamWatchdog.ClearPreviousCleanupGate();
                            Refresh();
                        }
                    }
                }
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                DrawCheckSummary("Runtime", "PICO Preview Runtime");
                DrawCheckSummary("Service", "PICO Streaming Service");
                DrawCheckSummary("Headset", "PICO Headset");
                DrawCheckSummary("Audio", "PICO Streaming Audio");
            }

            string sessionId = PicoOpenXRPreviewStreamWatchdog.ActiveSessionId;
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                EditorGUILayout.LabelField(
                    new GUIContent(
                        "Active media session: " + sessionId,
                        PicoOpenXRPreviewStreamWatchdog.StatusDetail),
                    EditorStyles.miniLabel);
            }

            EditorGUILayout.LabelField(
                new GUIContent(
                    "Watcher resources: " + PicoOpenXRPreviewStreamWatchdog.ResourceStatusDetail,
                    "The full diagnostics snapshot is refreshed only by the Refresh button or a settings change."),
                GetWrappedMiniLabel(),
                GUILayout.MinHeight(30f));
            EditorGUILayout.LabelField(
                $"Preflight snapshot: {reportGeneratedAt:yyyy-MM-dd HH:mm:ss} (manual refresh)",
                EditorStyles.miniLabel);
        }

        private static void GetLiveStatePresentation(
            PicoStreamHealthState state,
            out string headline,
            out string detail,
            out MessageType messageType)
        {
            detail = PicoOpenXRPreviewStreamWatchdog.StatusDetail;
            switch (state)
            {
                case PicoStreamHealthState.Armed:
                    headline = "ARMED - STARTING PLAY";
                    messageType = MessageType.Info;
                    break;
                case PicoStreamHealthState.Starting:
                    headline = "CONNECTING - WAITING FOR HEADSET ACK AND BOTH EYES";
                    messageType = MessageType.Info;
                    break;
                case PicoStreamHealthState.Streaming:
                    headline = "STABLE STREAMING";
                    messageType = MessageType.Info;
                    break;
                case PicoStreamHealthState.CleanupPending:
                    headline = "WAITING FOR PREVIOUS SESSION CLEANUP";
                    detail =
                        "Session " +
                        (string.IsNullOrWhiteSpace(
                            PicoOpenXRPreviewStreamWatchdog.PendingCleanupSessionId)
                            ? "unknown"
                            : PicoOpenXRPreviewStreamWatchdog.PendingCleanupSessionId) +
                        " will be verified on the next Refresh or Play attempt. " +
                        "No background log polling is running.";
                    messageType = MessageType.Warning;
                    break;
                case PicoStreamHealthState.Recovering:
                    headline = "CONNECTION FAILED - WAITING FOR SAFE PICO RESET";
                    messageType = MessageType.Error;
                    break;
                case PicoStreamHealthState.Warning:
                    headline = "STREAMING NOT CONFIRMED";
                    messageType = MessageType.Warning;
                    break;
                case PicoStreamHealthState.Failed:
                    headline = "LAST SESSION FAILED - READY TO RECHECK";
                    messageType = MessageType.Warning;
                    break;
                default:
                    headline = "READY TO PLAY";
                    detail = "Preflight passed. Start Play Mode to establish a new media session.";
                    messageType = MessageType.Info;
                    break;
            }
        }

        private void DrawCheckSummary(string label, string checkName)
        {
            PicoPreviewCheck match = null;
            if (report != null)
            {
                foreach (PicoPreviewCheck check in report.Checks)
                {
                    if (string.Equals(check.Name, checkName, StringComparison.Ordinal))
                    {
                        match = check;
                        break;
                    }
                }
            }

            string state = match == null
                ? "N/A"
                : match.State == PicoPreviewCheckState.Pass
                    ? "OK"
                    : match.State == PicoPreviewCheckState.Warning
                        ? "WARN"
                        : "ERROR";
            GUILayout.Label(
                new GUIContent($"{label}: {state}", match?.Detail ?? "No snapshot data."),
                EditorStyles.miniLabel,
                GUILayout.Width(175f));
        }

        private string BuildCopyReport()
        {
            return
                report +
                $"Live state: {PicoOpenXRPreviewStreamWatchdog.HealthState}\n" +
                $"Live detail: {PicoOpenXRPreviewStreamWatchdog.StatusDetail}\n" +
                $"Watcher resources: {PicoOpenXRPreviewStreamWatchdog.ResourceStatusDetail}\n";
        }

        private GUIStyle GetWrappedMiniLabel()
        {
            if (wrappedMiniLabel == null)
            {
                wrappedMiniLabel = new GUIStyle(EditorStyles.miniLabel)
                {
                    wordWrap = true
                };
            }

            return wrappedMiniLabel;
        }

        private bool DrawMachineSettings()
        {
            bool changed = false;
            EditorGUILayout.LabelField("Machine Settings", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
            {
                bool enabled = EditorGUILayout.Toggle(
                    new GUIContent("Enable PICO Preview", "Controls only this computer and this Unity project."),
                    PicoOpenXRPreviewSettings.Enabled);
                if (enabled != PicoOpenXRPreviewSettings.Enabled)
                {
                    PicoOpenXRPreviewSettings.Enabled = enabled;
                    changed = true;
                }

                changed |= DrawRuntimeManifestSetting();
                changed |= DrawPdcExecutableSetting();

                bool watchdogEnabled = EditorGUILayout.Toggle(
                    new GUIContent(
                        "Enable Stream Watchdog",
                        "Monitors only new Streaming Service log data while a Preview Play session starts."),
                    PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled);
                if (watchdogEnabled != PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
                {
                    PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled = watchdogEnabled;
                    changed = true;
                }

                using (new EditorGUI.DisabledScope(!watchdogEnabled))
                {
                    bool monitorDisconnects = EditorGUILayout.Toggle(
                        new GUIContent(
                            "Monitor Play Disconnects",
                            "Continues low-frequency monitoring after the first frame. Disabled by default."),
                        PicoOpenXRPreviewSettings.MonitorStreamDisconnects);
                    if (monitorDisconnects != PicoOpenXRPreviewSettings.MonitorStreamDisconnects)
                    {
                        PicoOpenXRPreviewSettings.MonitorStreamDisconnects = monitorDisconnects;
                        changed = true;
                    }
                }

                int port = EditorGUILayout.DelayedIntField(
                    new GUIContent(
                        "Service Check Port",
                        "Used only to verify the local Streaming Service health; it does not reconfigure PDC."),
                    PicoOpenXRPreviewSettings.StreamingServicePort);
                port = Mathf.Clamp(port, 1, ushort.MaxValue);
                if (port != PicoOpenXRPreviewSettings.StreamingServicePort)
                {
                    PicoOpenXRPreviewSettings.StreamingServicePort = port;
                    changed = true;
                }

                string speakerName = EditorGUILayout.DelayedTextField(
                    new GUIContent("Audio Endpoint", "Exact Windows playback endpoint name is preferred."),
                    PicoOpenXRPreviewSettings.StreamingSpeakerName);
                if (!string.Equals(
                        speakerName,
                        PicoOpenXRPreviewSettings.StreamingSpeakerName,
                        System.StringComparison.Ordinal))
                {
                    PicoOpenXRPreviewSettings.StreamingSpeakerName = speakerName;
                    changed = true;
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Reset Machine Settings", GUILayout.Width(165f)))
                    {
                        PicoOpenXRPreviewSettings.ResetMachineSettings();
                        changed = true;
                    }
                }

            }

            DrawResolvedEnvironment();
            return changed;
        }

        private static bool DrawRuntimeManifestSetting()
        {
            string current = PicoOpenXRPreviewSettings.RuntimeManifestOverride;
            string next = current;
            using (new EditorGUILayout.HorizontalScope())
            {
                next = EditorGUILayout.DelayedTextField(
                    new GUIContent("Runtime Override", "Leave empty to use automatic discovery."),
                    current);
                if (GUILayout.Button("Browse", GUILayout.Width(65f)))
                {
                    PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePreviewManifest();
                    string selected = EditorUtility.OpenFilePanel(
                        "Select PICO Preview OpenXR manifest",
                        GetInitialDirectory(current, resolution.Path),
                        "json");
                    if (!string.IsNullOrWhiteSpace(selected))
                    {
                        next = selected;
                    }
                }

                if (GUILayout.Button("Auto", GUILayout.Width(50f)))
                {
                    next = string.Empty;
                }
            }

            if (string.Equals(current, next, System.StringComparison.Ordinal))
            {
                return false;
            }

            PicoOpenXRPreviewSettings.RuntimeManifestOverride = next;
            return true;
        }

        private static bool DrawPdcExecutableSetting()
        {
            string current = PicoOpenXRPreviewSettings.PdcExecutableOverride;
            string next = current;
            using (new EditorGUILayout.HorizontalScope())
            {
                next = EditorGUILayout.DelayedTextField(
                    new GUIContent("PDC Override", "Leave empty to use automatic discovery."),
                    current);
                if (GUILayout.Button("Browse", GUILayout.Width(65f)))
                {
                    PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePdcExecutable();
                    string selected = EditorUtility.OpenFilePanel(
                        "Select PICO Developer Center",
                        GetInitialDirectory(current, resolution.Path),
                        "exe");
                    if (!string.IsNullOrWhiteSpace(selected))
                    {
                        next = selected;
                    }
                }

                if (GUILayout.Button("Auto", GUILayout.Width(50f)))
                {
                    next = string.Empty;
                }
            }

            if (string.Equals(current, next, System.StringComparison.Ordinal))
            {
                return false;
            }

            PicoOpenXRPreviewSettings.PdcExecutableOverride = next;
            return true;
        }

        private void DrawResolvedEnvironment()
        {
            EditorGUILayout.HelpBox(
                runtimeResolution.HasPath
                    ? $"Runtime [{runtimeResolution.Source}]\n{runtimeResolution.Path}"
                    : $"Runtime not found\n{runtimeResolution.Detail}",
                runtimeResolution.HasPath ? MessageType.Info : MessageType.Warning);
            EditorGUILayout.HelpBox(
                pdcResolution.HasPath
                    ? $"PDC [{pdcResolution.Source}]\n{pdcResolution.Path}"
                    : $"PDC executable not found\n{pdcResolution.Detail}",
                pdcResolution.HasPath ? MessageType.Info : MessageType.Warning);
            if (PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
            {
                EditorGUILayout.HelpBox(
                    streamingLogResolution.HasPath
                        ? $"Streaming log [{streamingLogResolution.Source}]\n{streamingLogResolution.Path}"
                        : $"Streaming log not found\n{streamingLogResolution.Detail}",
                    streamingLogResolution.HasPath ? MessageType.Info : MessageType.Warning);
            }
        }

        private static string GetInitialDirectory(string configuredPath, string resolvedPath)
        {
            string path = string.IsNullOrWhiteSpace(configuredPath) ? resolvedPath : configuredPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                return System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
            }

            string directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            return string.IsNullOrWhiteSpace(directory)
                ? System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles)
                : directory;
        }

        private static void OpenPdc()
        {
            PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePdcExecutable(true);
            if (!PicoOpenXRPreviewSettings.IsValidPdcExecutable(resolution.Path, out string error))
            {
                Debug.LogError(
                    "[PICO OpenXR Preview] PDC executable was not found. " +
                    "Select it in Machine Settings. " +
                    (error ?? resolution.Detail ?? string.Empty));
                return;
            }

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = resolution.Path,
                    WorkingDirectory = Path.GetDirectoryName(resolution.Path) ?? string.Empty,
                    UseShellExecute = false
                };
                PicoOpenXRRuntimeOverride.RestoreOverrideForChildProcess(startInfo);
                using Process process = Process.Start(startInfo);
            }
            catch (System.Exception exception)
            {
                Debug.LogError(
                    $"[PICO OpenXR Preview] Failed to open PDC '{resolution.Path}': " +
                    exception.GetBaseException().Message);
            }
        }
    }
}
