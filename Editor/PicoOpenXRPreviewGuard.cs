using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Hands.OpenXR;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
using NewInputSystem = UnityEngine.InputSystem.InputSystem;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    [InitializeOnLoad]
    internal static class PicoOpenXRPreviewGuard
    {
        private const double RuntimeStartupTimeoutSeconds = 35d;
        private const double RuntimePollIntervalSeconds = 0.25d;
        private static double runtimeStateDeadline;
        private static double nextRuntimeStatePoll;
        private static bool runtimeFailureStopRequested;

        static PicoOpenXRPreviewGuard()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                if (!PicoOpenXRPreviewSettings.Enabled)
                {
                    EditorApplication.update -= PollRuntimeState;
                    return;
                }

                ValidateBeforePlay();
                return;
            }

            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                if (!PicoOpenXRPreviewSettings.Enabled)
                {
                    return;
                }

                runtimeStateDeadline =
                    EditorApplication.timeSinceStartup + RuntimeStartupTimeoutSeconds;
                nextRuntimeStatePoll = 0d;
                runtimeFailureStopRequested = false;
                EditorApplication.update -= PollRuntimeState;
                EditorApplication.update += PollRuntimeState;
                return;
            }

            if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.EnteredEditMode)
            {
                EditorApplication.update -= PollRuntimeState;
            }
        }

        private static void ValidateBeforePlay()
        {
            if (!PicoOpenXRPreviewSettings.Enabled)
            {
                return;
            }

            PicoOpenXRPreviewSettings.InvalidateDiscoveryCache();
            if (!PicoOpenXRPreviewStreamWatchdog.TryConfirmPreviousCleanup(
                    out string cleanupError))
            {
                CancelPlay("Previous PICO Session Cleanup", cleanupError);
                return;
            }

            if (!PicoOpenXRRuntimeOverride.TryApplyForPlay(out string runtimeError))
            {
                CancelPlay("PICO Preview Runtime", runtimeError);
                return;
            }

            PicoPreviewReport report = PicoOpenXRPreviewDiagnostics.Evaluate();
            if (report.HasErrors)
            {
                CancelPlay("Preflight", report.BlockingSummary());
                return;
            }

            if (!PicoOpenXRPreviewAudioRouter.TryPrepareForPlay(out string audioError))
            {
                CancelPlay("PICO Streaming Audio", audioError);
                return;
            }

            if (report.WarningCount > 0)
            {
                Debug.LogWarning(
                    $"[PICO OpenXR Preview] Preflight passed with {report.WarningCount} warning(s). " +
                    "Open SoraTools/Diagnostics/PICO OpenXR Preview/Status for details.");
            }
        }

        private static void CancelPlay(string check, string detail)
        {
            EditorApplication.isPlaying = false;
            string summary = $"- {check}: {detail}";
            Debug.LogError("[PICO OpenXR Preview] Play Mode blocked:\n" + summary);
            EditorUtility.DisplayDialog(
                "PICO OpenXR Preview is not ready",
                summary + "\n\nOpen SoraTools/Diagnostics/PICO OpenXR Preview/Status for the full report.",
                "OK");
        }

        private static void PollRuntimeState()
        {
            if (!PicoOpenXRPreviewSettings.Enabled || !EditorApplication.isPlaying)
            {
                EditorApplication.update -= PollRuntimeState;
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (now < nextRuntimeStatePoll)
            {
                return;
            }

            nextRuntimeStatePoll = now + RuntimePollIntervalSeconds;

            XRLoader loader = XRGeneralSettings.Instance?.Manager?.activeLoader;
            var displays = new List<XRDisplaySubsystem>();
            SubsystemManager.GetInstances(displays);
            XRDisplaySubsystem display = displays.FirstOrDefault(subsystem => subsystem.running);
            var inputDevices = new List<InputDevice>();
            InputDevices.GetDevices(inputDevices);
            XRHandSubsystem handSubsystem = HandTracking.subsystem;
            if (handSubsystem != null && !handSubsystem.running)
            {
                handSubsystem = null;
            }
            string xrDeviceSummary = inputDevices.Count == 0
                ? "none"
                : string.Join(
                    ", ",
                    inputDevices.Select(device => $"{device.name}[{device.characteristics}]"));
            var inputSystemDevices = NewInputSystem.devices.Where(device =>
                (device.description.interfaceName ?? string.Empty).IndexOf(
                    "XR",
                    System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                (device.layout ?? string.Empty).IndexOf("XR", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                (device.name ?? string.Empty).IndexOf("PICO", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                device is MetaAimHand).ToArray();
            string inputSystemDeviceSummary = inputSystemDevices.Length == 0
                ? "none"
                : string.Join(
                    ", ",
                    inputSystemDevices.Select(device => $"{device.name}[{device.layout}]"));
            string metaAimSummary =
                $"left={DescribeMetaAimHand(MetaAimHand.left)}; " +
                $"right={DescribeMetaAimHand(MetaAimHand.right)}";
            string runtimeName;
            string runtimeVersion;

            try
            {
                runtimeName = OpenXRRuntime.name;
                runtimeVersion = OpenXRRuntime.version;
            }
            catch
            {
                runtimeName = "unavailable";
                runtimeVersion = "unavailable";
            }

            bool runtimeReady = string.Equals(
                runtimeName,
                PicoOpenXRPreviewSettings.PreviewRuntimeName,
                System.StringComparison.OrdinalIgnoreCase);
            bool runtimeNameAvailable =
                !string.Equals(runtimeName, "unavailable", System.StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(runtimeName);
            if (runtimeNameAvailable && !runtimeReady)
            {
                StopFailedRuntimeSession(
                    $"Unity loaded '{runtimeName} {runtimeVersion}' instead of " +
                    $"'{PicoOpenXRPreviewSettings.PreviewRuntimeName}'. The native OpenXR loader cached " +
                    "a different runtime before Preview became active; restart Unity before retrying.");
                return;
            }

            bool sessionReady = loader is OpenXRLoader && display != null && runtimeReady;
            bool inputReady = inputDevices.Count > 0 || inputSystemDevices.Length > 0;
            bool handSubsystemReady = handSubsystem != null;
            if (now < runtimeStateDeadline &&
                (!sessionReady || !inputReady || !handSubsystemReady))
            {
                return;
            }

            EditorApplication.update -= PollRuntimeState;
            if (loader is OpenXRLoader && display != null && runtimeReady)
            {
                Debug.Log(
                    $"[PICO OpenXR Preview] Session active. Loader={loader.GetType().Name}, " +
                    $"Runtime={runtimeName} {runtimeVersion}, Display={display.GetType().Name}, " +
                    $"XRDevices={xrDeviceSummary}, InputSystemDevices={inputSystemDeviceSummary}, " +
                    $"XRHands={(handSubsystem == null ? "not running" : $"running; leftTracked={handSubsystem.leftHand.isTracked}; rightTracked={handSubsystem.rightHand.isTracked}")}, " +
                    $"MetaAimHands={metaAimSummary}.");

                if (handSubsystem == null)
                {
                    Debug.LogWarning(
                        "[PICO OpenXR Preview] OpenXR started, but XRHandSubsystem is not running. " +
                        "Reapply the recommended configuration and restart Play Mode.");
                }

                return;
            }

            StopFailedRuntimeSession(
                $"OpenXR did not become ready within {RuntimeStartupTimeoutSeconds:0} seconds. " +
                $"Loader={loader?.GetType().Name ?? "none"}, Runtime={runtimeName} {runtimeVersion}, " +
                $"ExpectedRuntime={PicoOpenXRPreviewSettings.PreviewRuntimeName}, " +
                $"Display={(display == null ? "none" : display.GetType().Name)}.",
                waitForStreamingCleanup: true);
        }

        private static void StopFailedRuntimeSession(
            string detail,
            bool waitForStreamingCleanup = false)
        {
            EditorApplication.update -= PollRuntimeState;
            if (runtimeFailureStopRequested)
            {
                return;
            }

            runtimeFailureStopRequested = true;
            if (waitForStreamingCleanup)
            {
                Debug.LogError(
                    "[PICO OpenXR Preview] " + detail +
                    " Automatic Stop was suppressed because no session-matched PICO cleanup " +
                    "evidence is available. Stop only after PDC is ready; restart PDC/Streaming " +
                    "Service first if it remains stuck.");
                return;
            }

            Debug.LogError(
                "[PICO OpenXR Preview] " + detail +
                " This invalid Play session is being stopped to avoid a stuck OpenXR shutdown.");
            EditorApplication.delayCall += StopPlayOnDelayCall;
        }

        private static void StopPlayOnDelayCall()
        {
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPlaying = false;
            }
        }

        private static string DescribeMetaAimHand(MetaAimHand hand)
        {
            if (hand == null)
            {
                return "none";
            }

            try
            {
                float pinchStrength = hand.pinchStrengthIndex?.ReadValue() ?? 0f;
                bool pressed = hand.indexPressed != null && hand.indexPressed.isPressed;
                int rawFlags = hand.aimFlags?.ReadValue() ?? 0;
                return
                    $"{hand.name}[id={hand.deviceId}; added={hand.added}; enabled={hand.enabled}; " +
                    $"pinch={pinchStrength:F2}; pressed={pressed}; flags={(MetaAimFlags)rawFlags}]";
            }
            catch (System.Exception exception)
            {
                return $"{hand.name}[unavailable: {exception.GetBaseException().Message}]";
            }
        }
    }
}
