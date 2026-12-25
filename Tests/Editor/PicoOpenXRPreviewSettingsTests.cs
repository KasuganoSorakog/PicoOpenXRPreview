using System;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;

namespace SoraTools.PicoOpenXRPreview.Editor.Tests
{
    public sealed class PicoOpenXRPreviewSettingsTests
    {
        private string temporaryDirectory;
        private bool originalEnabled;
        private bool originalWatchdogEnabled;
        private bool originalMonitorDisconnects;
        private string originalRuntimeOverride;
        private string originalPdcOverride;
        private int originalPort;
        private string originalSpeaker;
        private string originalProcessRuntime;

        [SetUp]
        public void SetUp()
        {
            temporaryDirectory = Path.Combine(
                Path.GetTempPath(),
                "Pico OpenXR Preview Tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporaryDirectory);
            originalEnabled = PicoOpenXRPreviewSettings.Enabled;
            originalWatchdogEnabled = PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled;
            originalMonitorDisconnects = PicoOpenXRPreviewSettings.MonitorStreamDisconnects;
            originalRuntimeOverride = PicoOpenXRPreviewSettings.RuntimeManifestOverride;
            originalPdcOverride = PicoOpenXRPreviewSettings.PdcExecutableOverride;
            originalPort = PicoOpenXRPreviewSettings.StreamingServicePort;
            originalSpeaker = PicoOpenXRPreviewSettings.StreamingSpeakerName;
            PicoOpenXRPreviewSettings.Enabled = false;
            PicoOpenXRRuntimeOverride.RestoreProcessOverride();
            originalProcessRuntime = Environment.GetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                EnvironmentVariableTarget.Process);
        }

        [TearDown]
        public void TearDown()
        {
            PicoOpenXRPreviewSettings.Enabled = false;
            PicoOpenXRRuntimeOverride.RestoreProcessOverride();
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = originalRuntimeOverride;
            PicoOpenXRPreviewSettings.PdcExecutableOverride = originalPdcOverride;
            PicoOpenXRPreviewSettings.StreamingServicePort = originalPort;
            PicoOpenXRPreviewSettings.StreamingSpeakerName = originalSpeaker;
            PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled = originalWatchdogEnabled;
            PicoOpenXRPreviewSettings.MonitorStreamDisconnects = originalMonitorDisconnects;
            PicoOpenXRPreviewSettings.InvalidateDiscoveryCache();
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                originalProcessRuntime,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.Enabled = originalEnabled;

            if (Directory.Exists(temporaryDirectory))
            {
                Directory.Delete(temporaryDirectory, true);
            }
        }

        [Test]
        public void ValidateManifestSupportsNonDefaultDirectoryAndRelativeLibrary()
        {
            string runtimeDirectory = Path.Combine(temporaryDirectory, "Custom Install", "PicoPreviewXRRuntime");
            Directory.CreateDirectory(runtimeDirectory);
            string libraryPath = Path.Combine(runtimeDirectory, "picopreview-openxr.dll");
            File.WriteAllBytes(libraryPath, Array.Empty<byte>());
            string manifestPath = WriteManifest(runtimeDirectory, ".\\picopreview-openxr.dll");

            bool valid = PicoOpenXRPreviewSettings.TryValidatePreviewManifest(
                manifestPath,
                out string normalizedManifest,
                out string runtimeName,
                out string normalizedLibrary,
                out string error);

            Assert.That(valid, Is.True, error);
            Assert.That(normalizedManifest, Is.EqualTo(Path.GetFullPath(manifestPath)));
            Assert.That(runtimeName, Is.EqualTo(PicoOpenXRPreviewSettings.PreviewRuntimeName));
            Assert.That(normalizedLibrary, Is.EqualTo(Path.GetFullPath(libraryPath)));
        }

        [Test]
        public void ValidateManifestRejectsMissingRuntimeLibrary()
        {
            string runtimeDirectory = Path.Combine(temporaryDirectory, "PicoPreviewXRRuntime");
            Directory.CreateDirectory(runtimeDirectory);
            string manifestPath = WriteManifest(runtimeDirectory, ".\\missing.dll");

            bool valid = PicoOpenXRPreviewSettings.TryValidatePreviewManifest(
                manifestPath,
                out _,
                out _,
                out _,
                out string error);

            Assert.That(valid, Is.False);
            StringAssert.Contains("Runtime library not found", error);
        }

        [Test]
        public void DerivePreviewManifestFindsSiblingOfStreamingRuntime()
        {
            string streamingManifest = Path.Combine(
                temporaryDirectory,
                "Streaming Service",
                "openxr_runtime_pc",
                "PicoStreamingXRRuntime",
                "picostreaming-openxr.json");
            string expected = Path.Combine(
                temporaryDirectory,
                "Streaming Service",
                "openxr_runtime_pc",
                "PicoPreviewXRRuntime",
                "picopreview-openxr.json");

            Assert.That(
                PicoOpenXRPreviewSettings.DerivePreviewManifestCandidates(streamingManifest),
                Does.Contain(expected));
        }

        [Test]
        public void DeriveStreamingServiceLogFindsInstallRoot()
        {
            string manifest = Path.Combine(
                temporaryDirectory,
                "Streaming Service",
                "openxr_runtime_pc",
                "PicoPreviewXRRuntime",
                PicoOpenXRPreviewSettings.PreviewManifestFileName);
            string expected = Path.Combine(
                temporaryDirectory,
                "Streaming Service",
                "ps_server.log");

            Assert.That(
                PicoOpenXRPreviewSettings.DeriveStreamingServiceLogCandidates(manifest),
                Does.Contain(Path.GetFullPath(expected)));
        }

        [Test]
        public void ProcessStreamingRuntimeFindsSiblingPreviewRuntime()
        {
            string runtimeRoot = Path.Combine(temporaryDirectory, "Portable Streaming", "openxr_runtime_pc");
            string streamingManifest = Path.Combine(
                runtimeRoot,
                "PicoStreamingXRRuntime",
                "picostreaming-openxr.json");
            string previewDirectory = Path.Combine(runtimeRoot, "PicoPreviewXRRuntime");
            Directory.CreateDirectory(previewDirectory);
            File.WriteAllBytes(Path.Combine(previewDirectory, "picopreview-openxr.dll"), Array.Empty<byte>());
            string previewManifest = WriteManifest(previewDirectory, ".\\picopreview-openxr.dll");

            PicoOpenXRPreviewSettings.RuntimeManifestOverride = string.Empty;
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                streamingManifest,
                EnvironmentVariableTarget.Process);

            PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePreviewManifest(true);

            Assert.That(resolution.Path, Is.EqualTo(Path.GetFullPath(previewManifest)));
            Assert.That(resolution.Source, Does.Contain("process XR_RUNTIME_JSON"));
        }

        [Test]
        public void RuntimeDiscoveryCacheRefreshesOnlyWhenRequested()
        {
            string firstManifest = CreatePreviewManifest("First Runtime");
            string secondManifest = CreatePreviewManifest("Second Runtime");
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = string.Empty;
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                firstManifest,
                EnvironmentVariableTarget.Process);

            PicoPreviewPathResolution first = PicoOpenXRPreviewSettings.ResolvePreviewManifest(true);
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                secondManifest,
                EnvironmentVariableTarget.Process);
            PicoPreviewPathResolution cached = PicoOpenXRPreviewSettings.ResolvePreviewManifest();
            PicoPreviewPathResolution refreshed = PicoOpenXRPreviewSettings.ResolvePreviewManifest(true);

            Assert.That(first.Path, Is.EqualTo(Path.GetFullPath(firstManifest)));
            Assert.That(cached.Path, Is.EqualTo(first.Path));
            Assert.That(refreshed.Path, Is.EqualTo(Path.GetFullPath(secondManifest)));

            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                firstManifest,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.InvalidateDiscoveryCache();
            Assert.That(
                PicoOpenXRPreviewSettings.ResolvePreviewManifest().Path,
                Is.EqualTo(Path.GetFullPath(firstManifest)));
        }

        [Test]
        public void ExtractExecutablePathHandlesDisplayIconAndQuotedCommand()
        {
            string executable = Path.Combine(temporaryDirectory, "PICO Developer Center.exe");

            Assert.That(
                PicoOpenXRPreviewSettings.ExtractExecutablePath(executable + ",0"),
                Is.EqualTo(Path.GetFullPath(executable)));
            Assert.That(
                PicoOpenXRPreviewSettings.ExtractExecutablePath($"\"{executable}\" --argument"),
                Is.EqualTo(Path.GetFullPath(executable)));
        }

        [Test]
        public void ManualRuntimeOverrideIsAuthoritativeEvenWhenMissing()
        {
            string missingManifest = Path.Combine(temporaryDirectory, "missing", "picopreview-openxr.json");
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = missingManifest;

            PicoPreviewPathResolution resolution = PicoOpenXRPreviewSettings.ResolvePreviewManifest(true);

            Assert.That(resolution.IsManualOverride, Is.True);
            Assert.That(resolution.Path, Is.EqualTo(Path.GetFullPath(missingManifest)));
            Assert.That(resolution.Source, Does.Contain("manual"));
        }

        [Test]
        public void EnabledSettingCanBeDisabledAndRestored()
        {
            PicoOpenXRPreviewSettings.Enabled = false;
            Assert.That(PicoOpenXRPreviewSettings.Enabled, Is.False);

            PicoOpenXRPreviewSettings.Enabled = true;
            Assert.That(PicoOpenXRPreviewSettings.Enabled, Is.True);
        }

        [Test]
        public void ResetMachineSettingsDisablesPreviewByDefault()
        {
            PicoOpenXRPreviewSettings.Enabled = true;

            PicoOpenXRPreviewSettings.ResetMachineSettings();

            Assert.That(PicoOpenXRPreviewSettings.Enabled, Is.False);

            PicoOpenXRPreviewSettings.Enabled = true;
            Assert.That(PicoOpenXRPreviewSettings.Enabled, Is.True);
        }

        [Test]
        public void RuntimeOverrideRestoresExternalProcessValue()
        {
            string runtimeDirectory = Path.Combine(temporaryDirectory, "PicoPreviewXRRuntime");
            Directory.CreateDirectory(runtimeDirectory);
            File.WriteAllBytes(Path.Combine(runtimeDirectory, "picopreview-openxr.dll"), Array.Empty<byte>());
            string manifestPath = WriteManifest(runtimeDirectory, ".\\picopreview-openxr.dll");
            string externalRuntime = Path.Combine(temporaryDirectory, "external-openxr.json");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalRuntime,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.Enabled = true;
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = manifestPath;

            Assert.That(PicoOpenXRRuntimeOverride.TryApplyForPlay(out string error), Is.True, error);
            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(Path.GetFullPath(manifestPath)));

            PicoOpenXRRuntimeOverride.RestoreProcessOverride();
            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(externalRuntime));
        }

        [Test]
        public void EnablingPreviewAppliesRuntimeImmediatelyInEditMode()
        {
            string manifestPath = CreatePreviewManifest("Immediate Runtime");
            string externalRuntime = Path.Combine(temporaryDirectory, "external-openxr.json");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalRuntime,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = manifestPath;

            PicoOpenXRPreviewSettings.Enabled = true;

            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(Path.GetFullPath(manifestPath)));
        }

        [Test]
        public void InvalidRuntimeChangeRestoresExternalProcessValue()
        {
            string manifestPath = CreatePreviewManifest("Valid Runtime");
            string externalRuntime = Path.Combine(temporaryDirectory, "external-openxr.json");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalRuntime,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = manifestPath;
            PicoOpenXRPreviewSettings.Enabled = true;
            Assert.That(PicoOpenXRRuntimeOverride.TryApplyForPlay(out string applyError), Is.True, applyError);

            PicoOpenXRPreviewSettings.RuntimeManifestOverride =
                Path.Combine(temporaryDirectory, "missing", "picopreview-openxr.json");

            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(externalRuntime));
            Assert.That(
                PicoOpenXRRuntimeOverride.TryApplyForPlay(out string invalidError),
                Is.False);
            StringAssert.Contains("not found", invalidError);
        }

        [Test]
        public void ChildPdcProcessReceivesExternalRuntimeInsteadOfPreviewOverride()
        {
            string manifestPath = CreatePreviewManifest("Child Process Runtime");
            string externalRuntime = Path.Combine(temporaryDirectory, "external-openxr.json");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalRuntime,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = manifestPath;
            PicoOpenXRPreviewSettings.Enabled = true;
            var startInfo = new ProcessStartInfo
            {
                FileName = "PICO Developer Center.exe",
                UseShellExecute = false
            };

            PicoOpenXRRuntimeOverride.RestoreOverrideForChildProcess(startInfo);

            Assert.That(
                startInfo.EnvironmentVariables[PicoOpenXRRuntimeOverride.EnvironmentVariableName],
                Is.EqualTo(externalRuntime));
        }

        [Test]
        public void ChildPdcProcessRemovesPluginOwnedRuntimeWhenNoOriginalExists()
        {
            string manifestPath = CreatePreviewManifest("Child Process Null Runtime");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                null,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = manifestPath;
            PicoOpenXRPreviewSettings.Enabled = true;
            var startInfo = new ProcessStartInfo
            {
                FileName = "PICO Developer Center.exe",
                UseShellExecute = false
            };

            PicoOpenXRRuntimeOverride.RestoreOverrideForChildProcess(startInfo);

            Assert.That(
                startInfo.EnvironmentVariables[PicoOpenXRRuntimeOverride.EnvironmentVariableName],
                Is.Null);
        }

        [Test]
        public void DisablingPreviewDoesNotClearExternalProcessValue()
        {
            PicoOpenXRRuntimeOverride.RestoreProcessOverride();
            string externalRuntime = Path.Combine(temporaryDirectory, "external-openxr.json");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalRuntime,
                EnvironmentVariableTarget.Process);

            PicoOpenXRPreviewSettings.Enabled = false;

            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(externalRuntime));
        }

        [Test]
        public void DisablingPreviewRestoresAnOwnedProcessOverride()
        {
            string manifestPath = CreatePreviewManifest("Selected Runtime");
            string externalRuntime = Path.Combine(temporaryDirectory, "external-openxr.json");
            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalRuntime,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.Enabled = true;
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = manifestPath;

            Assert.That(PicoOpenXRRuntimeOverride.TryApplyForPlay(out string error), Is.True, error);

            PicoOpenXRPreviewSettings.Enabled = false;

            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(externalRuntime));
        }

        [Test]
        public void RuntimeOverrideRestoresValidExternalPreviewRuntime()
        {
            string externalDirectory = Path.Combine(temporaryDirectory, "External", "PicoPreviewXRRuntime");
            Directory.CreateDirectory(externalDirectory);
            File.WriteAllBytes(Path.Combine(externalDirectory, "picopreview-openxr.dll"), Array.Empty<byte>());
            string externalManifest = WriteManifest(externalDirectory, ".\\picopreview-openxr.dll");

            string selectedDirectory = Path.Combine(temporaryDirectory, "Selected", "PicoPreviewXRRuntime");
            Directory.CreateDirectory(selectedDirectory);
            File.WriteAllBytes(Path.Combine(selectedDirectory, "picopreview-openxr.dll"), Array.Empty<byte>());
            string selectedManifest = WriteManifest(selectedDirectory, ".\\picopreview-openxr.dll");

            Environment.SetEnvironmentVariable(
                PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                externalManifest,
                EnvironmentVariableTarget.Process);
            PicoOpenXRPreviewSettings.Enabled = true;
            PicoOpenXRPreviewSettings.RuntimeManifestOverride = selectedManifest;

            Assert.That(PicoOpenXRRuntimeOverride.TryApplyForPlay(out string error), Is.True, error);
            PicoOpenXRRuntimeOverride.RestoreProcessOverride();

            Assert.That(
                Environment.GetEnvironmentVariable(
                    PicoOpenXRRuntimeOverride.EnvironmentVariableName,
                    EnvironmentVariableTarget.Process),
                Is.EqualTo(Path.GetFullPath(externalManifest)));
        }

        [Test]
        public void PdcValidationRejectsIconAndAcceptsExecutable()
        {
            string iconPath = Path.Combine(temporaryDirectory, "icon.ico");
            string executablePath = Path.Combine(temporaryDirectory, "PICO Developer Center.exe");
            File.WriteAllBytes(iconPath, Array.Empty<byte>());
            File.WriteAllBytes(executablePath, Array.Empty<byte>());

            Assert.That(PicoOpenXRPreviewSettings.IsValidPdcExecutable(iconPath, out _), Is.False);
            Assert.That(PicoOpenXRPreviewSettings.IsValidPdcExecutable(executablePath, out string error), Is.True, error);
        }

        [Test]
        public void AudioOwnershipUsesPidAndProcessStartTime()
        {
            using Process currentProcess = Process.GetCurrentProcess();
            long startTime = currentProcess.StartTime.ToUniversalTime().Ticks;

            Assert.That(
                PicoOpenXRPreviewAudioRouter.IsMatchingUnityProcess(currentProcess.Id, startTime),
                Is.True);
            Assert.That(
                PicoOpenXRPreviewAudioRouter.IsMatchingUnityProcess(currentProcess.Id, startTime + 1),
                Is.False);
        }

        [Test]
        public void PdcDeviceStateAcceptsHubCallbackBeforeNetworkConnectionEvent()
        {
            var accumulator = new PicoOpenXRPreviewDiagnostics.PdcDeviceLogAccumulator();
            accumulator.ProcessLine("[current connect deviceId]: PA9410MGK1230288G");
            accumulator.ProcessLine("HubServiceStateUpdatedCallback: 2");
            accumulator.ProcessLine("ReceiveCommandMsgCallback: screen_status_on");
            accumulator.ProcessLine(
                "deviceConnected: PA9410MGK1230288G, PICO 4 Ultra Enterprise, , 0, net");

            PicoOpenXRPreviewDiagnostics.PdcDeviceState state =
                accumulator.ToDeviceState("pdc-common.log");

            Assert.That(state.Connected, Is.True);
            Assert.That(state.HubReady, Is.True);
            Assert.That(state.ScreenAwake, Is.True);
        }

        [Test]
        public void PdcDeviceStateDoesNotReuseStateAfterSelectedDeviceChanges()
        {
            var accumulator = new PicoOpenXRPreviewDiagnostics.PdcDeviceLogAccumulator();
            accumulator.ProcessLine("[current connect deviceId]: PA9410MGK1230288G");
            accumulator.ProcessLine("HubServiceStateUpdatedCallback: 2");
            accumulator.ProcessLine("ReceiveCommandMsgCallback: screen_status_on");
            accumulator.ProcessLine(
                "deviceConnected: PA9410MGK1230288G, PICO 4 Ultra Enterprise, , 1, usb");

            accumulator.ProcessLine("[current connect deviceId]: PA9410MGJ9091341G");
            accumulator.ProcessLine(
                "deviceConnected: PA9410MGK1230288G, PICO 4 Ultra Enterprise, , 0, net");
            PicoOpenXRPreviewDiagnostics.PdcDeviceState state =
                accumulator.ToDeviceState("pdc-common.log");

            Assert.That(state.Connected, Is.False);
            Assert.That(state.HubReady, Is.False);
            Assert.That(state.ScreenAwake, Is.Null);
        }

        [Test]
        public void PdcDeviceStateKeepsUsbReadyWhenNetworkConnectionDisconnects()
        {
            var accumulator = new PicoOpenXRPreviewDiagnostics.PdcDeviceLogAccumulator();
            accumulator.ProcessLine("[current connect deviceId]: PA9410MGK1230288G");
            accumulator.ProcessLine("HubServiceStateUpdatedCallback: 2");
            accumulator.ProcessLine("ReceiveCommandMsgCallback: screen_status_on");
            accumulator.ProcessLine(
                "deviceConnected: PA9410MGK1230288G, PICO 4 Ultra Enterprise, , 1, usb");
            accumulator.ProcessLine(
                "deviceConnected: PA9410MGK1230288G, PICO 4 Ultra Enterprise, , 0, net");
            accumulator.ProcessLine("deviceDisconnected: PA9410MGK1230288G, 0, 0");

            PicoOpenXRPreviewDiagnostics.PdcDeviceState state =
                accumulator.ToDeviceState("pdc-common.log");

            Assert.That(state.Connected, Is.True);
            Assert.That(state.HubReady, Is.True);
            Assert.That(state.ScreenAwake, Is.True);
        }

        [Test]
        public void PdcDeviceStateClearsReadinessAfterAllConnectionsDisconnect()
        {
            var accumulator = new PicoOpenXRPreviewDiagnostics.PdcDeviceLogAccumulator();
            accumulator.ProcessLine("[current connect deviceId]: PA9410MGK1230288G");
            accumulator.ProcessLine("HubServiceStateUpdatedCallback: 2");
            accumulator.ProcessLine("ReceiveCommandMsgCallback: screen_status_on");
            accumulator.ProcessLine(
                "deviceConnected: PA9410MGK1230288G, PICO 4 Ultra Enterprise, , 1, usb");
            accumulator.ProcessLine("deviceDisconnected: PA9410MGK1230288G, 1, 0");

            PicoOpenXRPreviewDiagnostics.PdcDeviceState state =
                accumulator.ToDeviceState("pdc-common.log");

            Assert.That(state.Connected, Is.False);
            Assert.That(state.HubReady, Is.False);
            Assert.That(state.ScreenAwake, Is.Null);
        }

        [Test]
        public void PdcDeviceStateParsesKeyValueStreamingServiceEvents()
        {
            var accumulator = new PicoOpenXRPreviewDiagnostics.PdcDeviceLogAccumulator();
            accumulator.ProcessLine(
                "[2026-12-24 15:42:06.694] [info]  [nonSwan][StreamingService] Device disconnected deviceId=PA9410MGK8130551G connectionType=1");
            accumulator.ProcessLine(
                "[2026-12-24 15:42:06.695] [info]  [nonSwan][srs ui state] light=RED state=waiting_device service=connected(1) device=abnormal(0) deviceId=-");
            accumulator.ProcessLine("[2026-12-24 15:42:14.606] [info]  [current connect deviceId]:  PA9410MGK8130551G");
            accumulator.ProcessLine(
                "[2026-12-24 15:42:16.402] [info]  [nonSwan][StreamingService] Device connected deviceId=PA9410MGK8130551G name=PICO 4 Ultra Enterprise version= connectionType=1");
            accumulator.ProcessLine(
                "[2026-12-24 15:42:16.521] [info]  [nonSwan][StreamingService] ---------------HubServiceStateUpdatedCallback----------------: 2");

            PicoOpenXRPreviewDiagnostics.PdcDeviceState state =
                accumulator.ToDeviceState("pdc-common.log");

            Assert.That(state.Connected, Is.True);
            Assert.That(state.HubReady, Is.True);
            StringAssert.Contains("Device connected", state.Detail);

            accumulator.ProcessLine(
                "[2026-12-24 15:50:00.000] [info]  [nonSwan][StreamingService] Device disconnected deviceId=PA9410MGK8130551G connectionType=1");
            state = accumulator.ToDeviceState("pdc-common.log");
            Assert.That(state.Connected, Is.False);
            Assert.That(state.HubReady, Is.False);
        }

        [Test]
        public void StreamingServiceLogCandidatesTolerateMissingManifest()
        {
            Assert.That(PicoOpenXRPreviewSettings.DeriveStreamingServiceLogCandidates(null), Is.Empty);
            Assert.That(PicoOpenXRPreviewSettings.DeriveStreamingServiceLogCandidates(string.Empty), Is.Empty);
            Assert.That(PicoOpenXRPreviewSettings.SafeGetDirectoryName(string.Empty), Is.Null);
        }

        [Test]
        public void StreamingLogSessionRequiresBothEyeFirstFrames()
        {
            var session = new PicoStreamingLogSession();
            session.ProcessLine(
                "ConnectToService: {client_id: \"client-a\" client_description: \"OpenXRRuntimeEngine\"}");
            session.ProcessLine("SetSessionParamToPeer: start streaming, (1920,1920)");
            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-a\" " +
                "conn_info {id= connection-a,type= Usb,device_info {id= device-a,name= PICO}}");
            session.ProcessLine(
                "ProcessPeerSessionParam: remote session param {session_id: \"session-a\"}");
            session.ProcessLine(
                "streaming_session_external.cpp:252 SetRemoteSessionParam: session_param " +
                "{session_id: \"session-a\"}, this= 0x111");

            PicoStreamingLogEvent left = session.ProcessLine(
                "video_sender_dynamic.cpp:27 SendEncodedImage: {frame_index: 0 " +
                "layer_frame_type: 0}, this= 0x1");
            PicoStreamingLogEvent right = session.ProcessLine(
                "video_sender_dynamic.cpp:27 SendEncodedImage: {frame_index: 0 " +
                "layer_frame_type: 1}, this= 0x2");

            Assert.That(left, Is.EqualTo(PicoStreamingLogEvent.Progress));
            Assert.That(right, Is.EqualTo(PicoStreamingLogEvent.StreamingReady));
            Assert.That(session.IsStreamingReady, Is.True);
            Assert.That(session.ClientId, Is.EqualTo("client-a"));
            Assert.That(session.SessionId, Is.EqualTo("session-a"));
            Assert.That(session.ConnectionId, Is.EqualTo("connection-a"));
            Assert.That(session.ConnectionType, Is.EqualTo("Usb"));
            Assert.That(session.DeviceId, Is.EqualTo("device-a"));
            Assert.That(session.NativeSessionHandle, Is.EqualTo("0x111"));
            Assert.That(session.PeerSessionAcknowledged, Is.True);
        }

        [Test]
        public void StreamingLogSessionIgnoresFirstFramesBeforeCurrentSessionParameters()
        {
            var session = new PicoStreamingLogSession();

            session.ProcessLine(
                "video_stream_encoder.cpp:213 OnEncodedFrame: {frame_index: 0 " +
                "layer_frame_type: 0}, this= 0x1");
            PicoStreamingLogEvent staleRight = session.ProcessLine(
                "video_stream_encoder.cpp:213 OnEncodedFrame: {frame_index: 0 " +
                "layer_frame_type: 1}, this= 0x2");

            Assert.That(staleRight, Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(session.IsStreamingReady, Is.False);
        }

        [Test]
        public void StreamingLogSessionRequiresPeerAckAndSentFramesNotEncoderOutput()
        {
            var session = new PicoStreamingLogSession();
            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-a\" " +
                "conn_info {id= connection-a,type= Usb,device_info {id= device-a,name= PICO}}");
            session.ProcessLine(
                "ProcessPeerSessionParam: remote session param {session_id: \"session-a\"}");

            Assert.That(
                session.ProcessLine(
                    "video_stream_encoder.cpp:213 OnEncodedFrame: {frame_index: 0 " +
                    "layer_frame_type: 0}"),
                Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(
                session.ProcessLine(
                    "video_stream_encoder.cpp:213 OnEncodedFrame: {frame_index: 0 " +
                    "layer_frame_type: 1}"),
                Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(session.IsStreamingReady, Is.False);
        }

        [Test]
        public void StreamingLogSessionDetectsConnectionLossAndCleanup()
        {
            var session = new PicoStreamingLogSession();
            session.ProcessLine(
                "ConnectToService: {client_id: \"client-a\" client_description: \"OpenXRRuntimeEngine\"}");
            session.ProcessLine("SetSessionParamToPeer: start streaming, (1920,1920)");
            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-a\" " +
                "conn_info {id= connection-a,type= Usb,device_info {id= device-a,name= PICO}}");
            session.ProcessLine(
                "ProcessPeerSessionParam: remote session param {session_id: \"session-a\"}");
            session.ProcessLine(
                "streaming_session_external.cpp:252 SetRemoteSessionParam: session_param " +
                "{session_id: \"session-a\"}, this= 0x111");

            PicoStreamingLogEvent lost = session.ProcessLine(
                "TryToRemoveTargetConnection: target device removed, " +
                "conn_info {id= connection-a,type= Usb,device_info {id= device-a,name= PICO}}");
            PicoStreamingLogEvent unrelatedReset = session.ProcessLine(
                "streaming_session_external.cpp:463 Reset: reset streaming_session completed, this= 0x222");
            PicoStreamingLogEvent reset = session.ProcessLine(
                "streaming_session_external.cpp:463 Reset: reset streaming_session completed, this= 0x111");

            Assert.That(lost, Is.EqualTo(PicoStreamingLogEvent.ConnectionLost));
            Assert.That(unrelatedReset, Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(reset, Is.EqualTo(PicoStreamingLogEvent.ServiceResetCompleted));
        }

        [Test]
        public void StreamingLogSessionIgnoresUnrelatedClientDeviceAndSessionEvents()
        {
            var session = new PicoStreamingLogSession();
            session.ProcessLine(
                "ConnectToService: {client_id: \"client-a\" client_description: \"OpenXRRuntimeEngine\"}");
            session.ProcessLine("SetSessionParamToPeer: start streaming, (1920,1920)");
            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-a\" " +
                "conn_info {id= connection-a,type= Usb,device_info {id= device-a,name= PICO}}");

            Assert.That(
                session.ProcessLine(
                    "TryToRemoveTargetConnection: target device removed, " +
                    "conn_info {id= other-connection,type= Usb,device_info {id= device-b,name= PICO}}"),
                Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(
                session.ProcessLine(
                    "ConnectToPeerService: connect success, " +
                    "conn_info {id= tcp-connection,type= Tcp,device_info {id= device-a,name= PICO}}"),
                Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(
                session.ProcessLine(
                    "RemoveDriverClient: remove driver_client, { id= client-b," +
                    "description= OpenXRRuntimeEngine}"),
                Is.EqualTo(PicoStreamingLogEvent.None));
            Assert.That(
                session.ProcessLine(
                    "RemoveDriverClient: stop streaming, {session_id: \"session-b\"}"),
                Is.EqualTo(PicoStreamingLogEvent.None));
        }

        [Test]
        public void StreamingLogSessionClearsConnectionIdentityWhenSessionChanges()
        {
            var session = new PicoStreamingLogSession();
            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-a\" " +
                "conn_info {id= connection-a,type= Usb,device_info {id= device-a,name= PICO}}");

            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-b\"");

            Assert.That(session.SessionId, Is.EqualTo("session-b"));
            Assert.That(session.ConnectionId, Is.Null);
            Assert.That(session.ConnectionType, Is.Null);
            Assert.That(session.DeviceId, Is.Null);
        }

        [Test]
        public void StreamingCleanupConfirmationMatchesNativeSessionHandle()
        {
            string text =
                "RemoveDriverClient: stop streaming, {session_id: \"session-a\"}\n" +
                "streaming_session_external.cpp:463 Reset: reset streaming_session completed, this= 0x222\n" +
                "streaming_session_external.cpp:463 Reset: reset streaming_session completed, this= 0x111\n";

            Assert.That(
                PicoStreamingLogSession.ContainsCleanupConfirmation(text, "session-a", "0x111"),
                Is.True);
            Assert.That(
                PicoStreamingLogSession.ContainsCleanupConfirmation(text, "session-a", "0x333"),
                Is.False);
        }

        [Test]
        public void StreamingCleanupScannerRejectsOldResetBeforeCurrentSessionStop()
        {
            var scanner = new PicoStreamingCleanupScanner("session-a", "0x111");

            Assert.That(
                scanner.ProcessLine(
                    "streaming_session_external.cpp:463 Reset: " +
                    "reset streaming_session completed, this= 0x111"),
                Is.False);
            Assert.That(
                scanner.ProcessLine(
                    "RemoveDriverClient: stop streaming, {session_id: \"session-a\"}"),
                Is.False);
            Assert.That(
                scanner.ProcessLine(
                    "streaming_session_external.cpp:463 Reset: " +
                    "reset streaming_session completed, this= 0x111"),
                Is.True);
        }

        [Test]
        public void StreamWatchdogDoesNotResumeHealthyPlayWithoutArmedBaseline()
        {
            Assert.That(
                PicoOpenXRPreviewStreamWatchdog.ShouldStartMonitoring(
                    previewEnabled: true,
                    watchdogEnabled: true,
                    isPlaying: true,
                    hasArmedBaseline: false),
                Is.False);
            Assert.That(
                PicoOpenXRPreviewStreamWatchdog.ShouldStartMonitoring(
                    previewEnabled: true,
                    watchdogEnabled: true,
                    isPlaying: true,
                    hasArmedBaseline: true),
                Is.True);
            Assert.That(
                PicoOpenXRPreviewStreamWatchdog.ShouldStartMonitoring(
                    previewEnabled: true,
                    watchdogEnabled: true,
                    isPlaying: false,
                    hasArmedBaseline: true),
                Is.False);
        }

        [Test]
        public void StreamingCleanupConfirmationWithoutHandleRequiresMatchingSessionStop()
        {
            string unrelated =
                "RemoveDriverClient: stop streaming, {session_id: \"session-b\"}\n" +
                "streaming_session_external.cpp:463 Reset: reset streaming_session completed\n";
            string matching =
                "RemoveDriverClient: stop streaming, {session_id: \"session-a\"}\n" +
                "streaming_session_external.cpp:463 Reset: reset streaming_session completed\n";

            Assert.That(
                PicoStreamingLogSession.ContainsCleanupConfirmation(unrelated, "session-a", null),
                Is.False);
            Assert.That(
                PicoStreamingLogSession.ContainsCleanupConfirmation(matching, "session-a", null),
                Is.True);
        }

        [Test]
        public void StreamingLogSessionDetectsConnectionReplacement()
        {
            var session = new PicoStreamingLogSession();
            session.ProcessLine("SetSessionParamToPeer: start streaming, (1920,1920)");
            session.ProcessLine(
                "SetSessionParamToPeer: send session_param to peer, session_id: \"session-a\" " +
                "conn_info {id= old-connection,type= Usb,device_info {id= device-a,name= PICO}}");

            PicoStreamingLogEvent replaced = session.ProcessLine(
                "ConnectToPeerService: connect success, " +
                "conn_info {id= new-connection,type= Usb,device_info {id= device-a,name= PICO}}");

            Assert.That(replaced, Is.EqualTo(PicoStreamingLogEvent.ConnectionReplaced));
            Assert.That(session.ReplacementConnectionId, Is.EqualTo("new-connection"));
        }

        private string CreatePreviewManifest(string folderName)
        {
            string runtimeDirectory = Path.Combine(temporaryDirectory, folderName, "PicoPreviewXRRuntime");
            Directory.CreateDirectory(runtimeDirectory);
            File.WriteAllBytes(Path.Combine(runtimeDirectory, "picopreview-openxr.dll"), Array.Empty<byte>());
            return WriteManifest(runtimeDirectory, ".\\picopreview-openxr.dll");
        }

        private static string WriteManifest(string directory, string libraryPath)
        {
            string manifestPath = Path.Combine(directory, PicoOpenXRPreviewSettings.PreviewManifestFileName);
            File.WriteAllText(
                manifestPath,
                "{\n" +
                "  \"file_format_version\": \"1.0.0\",\n" +
                "  \"runtime\": {\n" +
                $"    \"library_path\": \"{libraryPath.Replace("\\", "\\\\")}\",\n" +
                $"    \"name\": \" {PicoOpenXRPreviewSettings.PreviewRuntimeName}\"\n" +
                "  }\n" +
                "}");
            return manifestPath;
        }
    }
}
