using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    internal enum PicoStreamingLogEvent
    {
        None,
        Progress,
        StreamingReady,
        ConnectionLost,
        ConnectionReplaced,
        ServiceResetCompleted
    }

    internal enum PicoStreamHealthState
    {
        Disabled,
        Idle,
        Armed,
        Starting,
        Streaming,
        CleanupPending,
        Recovering,
        Warning,
        Failed
    }

    internal sealed class PicoStreamingCleanupScanner
    {
        private readonly string sessionId;
        private readonly string nativeSessionHandle;
        private bool matchingSessionStopped;

        internal PicoStreamingCleanupScanner(string sessionId, string nativeSessionHandle)
        {
            this.sessionId = sessionId;
            this.nativeSessionHandle = nativeSessionHandle;
            matchingSessionStopped = string.IsNullOrWhiteSpace(sessionId);
        }

        internal bool ProcessLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            if (!matchingSessionStopped &&
                Contains(line, "RemoveDriverClient: stop streaming") &&
                Contains(line, $"session_id: \"{sessionId}\""))
            {
                matchingSessionStopped = true;
            }

            if (!matchingSessionStopped ||
                !Contains(line, "streaming_session_external.cpp") ||
                !Contains(line, "Reset: reset streaming_session completed"))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(nativeSessionHandle))
            {
                return true;
            }

            string resetHandle = ExtractTokenValue(line, "this= ", ',');
            return !string.IsNullOrWhiteSpace(resetHandle) &&
                string.Equals(
                    resetHandle,
                    nativeSessionHandle,
                    StringComparison.OrdinalIgnoreCase);
        }

        private static bool Contains(string value, string fragment)
        {
            return value.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractTokenValue(string line, string marker, char terminator)
        {
            int start = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            start += marker.Length;
            int end = line.IndexOf(terminator, start);
            if (end < 0)
            {
                end = line.Length;
            }

            string value = line.Substring(start, end - start).Trim();
            return value.Length == 0 ? null : value;
        }
    }

    internal sealed class PicoStreamingLogSession
    {
        private bool leftFirstFrame;
        private bool rightFirstFrame;

        internal string ClientId { get; private set; }
        internal string SessionId { get; private set; }
        internal string ConnectionId { get; private set; }
        internal string ConnectionType { get; private set; }
        internal string DeviceId { get; private set; }
        internal string ReplacementConnectionId { get; private set; }
        internal string NativeSessionHandle { get; private set; }
        internal bool SessionStarted { get; private set; }
        internal bool SessionParametersSent { get; private set; }
        internal bool PeerSessionAcknowledged { get; private set; }
        internal bool IsStreamingReady => leftFirstFrame && rightFirstFrame;

        internal PicoStreamingLogEvent ProcessLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return PicoStreamingLogEvent.None;
            }

            if (Contains(line, "OpenXRRuntimeEngine") &&
                Contains(line, "ConnectToService"))
            {
                string clientId = ExtractQuotedValue(line, "client_id: \"");
                if (!SessionStarted && !string.IsNullOrWhiteSpace(clientId))
                {
                    ClientId = clientId;
                }

                return PicoStreamingLogEvent.Progress;
            }

            if (Contains(line, "SetSessionParamToPeer: start streaming"))
            {
                SessionStarted = true;
                return PicoStreamingLogEvent.Progress;
            }

            if (Contains(line, "SetSessionParamToPeer: send session_param to peer"))
            {
                string nextSessionId = ExtractQuotedValue(line, "session_id: \"");
                if (!string.IsNullOrWhiteSpace(nextSessionId) &&
                    !string.Equals(nextSessionId, SessionId, StringComparison.OrdinalIgnoreCase))
                {
                    leftFirstFrame = false;
                    rightFirstFrame = false;
                    PeerSessionAcknowledged = false;
                    NativeSessionHandle = null;
                    ConnectionId = null;
                    ConnectionType = null;
                    DeviceId = null;
                    ReplacementConnectionId = null;
                }

                SessionStarted = true;
                SessionParametersSent = true;
                SessionId = nextSessionId ?? SessionId;
                ConnectionId = ExtractTokenValue(line, "conn_info {id= ", ',') ?? ConnectionId;
                ConnectionType = ExtractConnectionType(line) ?? ConnectionType;
                DeviceId = ExtractTokenValue(line, "device_info {id= ", ',') ?? DeviceId;
                return PicoStreamingLogEvent.Progress;
            }

            if (SessionParametersSent &&
                Contains(line, "ProcessPeerSessionParam: remote session param") &&
                LineContainsSessionId(line, SessionId))
            {
                PeerSessionAcknowledged = true;
                return PicoStreamingLogEvent.Progress;
            }

            if (PeerSessionAcknowledged &&
                Contains(line, "streaming_session_external.cpp") &&
                Contains(line, "SetRemoteSessionParam") &&
                LineContainsSessionId(line, SessionId))
            {
                NativeSessionHandle = ExtractTokenValue(line, "this= ", ',') ?? NativeSessionHandle;
                return PicoStreamingLogEvent.Progress;
            }

            if (PeerSessionAcknowledged &&
                Contains(line, "SendEncodedImage") &&
                Contains(line, "frame_index: 0"))
            {
                if (Contains(line, "layer_frame_type: 0"))
                {
                    leftFirstFrame = true;
                }

                if (Contains(line, "layer_frame_type: 1"))
                {
                    rightFirstFrame = true;
                }

                return IsStreamingReady
                    ? PicoStreamingLogEvent.StreamingReady
                    : PicoStreamingLogEvent.Progress;
            }

            if (Contains(line, "coming the first frame"))
            {
                return PicoStreamingLogEvent.Progress;
            }

            if (Contains(line, "streaming_session_external.cpp") &&
                Contains(line, "Reset: reset streaming_session completed"))
            {
                string resetHandle = ExtractTokenValue(line, "this= ", ',');
                if (string.IsNullOrWhiteSpace(NativeSessionHandle) ||
                    string.Equals(
                        resetHandle,
                        NativeSessionHandle,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return PicoStreamingLogEvent.ServiceResetCompleted;
                }

                return PicoStreamingLogEvent.None;
            }

            if (SessionParametersSent &&
                Contains(line, "TryToRemoveTargetConnection: target device removed"))
            {
                string removedConnectionId = ExtractTokenValue(line, "conn_info {id= ", ',');
                string removedConnectionType = ExtractConnectionType(line);
                string removedDeviceId = ExtractTokenValue(line, "device_info {id= ", ',');
                if (IdentifiersEqual(removedConnectionId, ConnectionId) &&
                    IdentifiersEqual(removedConnectionType, ConnectionType) &&
                    IdentifiersEqual(removedDeviceId, DeviceId))
                {
                    return PicoStreamingLogEvent.ConnectionLost;
                }
            }

            if (SessionParametersSent &&
                Contains(line, "RemoveDriverClient: remove driver_client") &&
                Contains(line, "OpenXRRuntimeEngine"))
            {
                string removedClientId = ExtractTokenValue(line, "{ id= ", ',');
                if (IdentifiersEqual(removedClientId, ClientId))
                {
                    return PicoStreamingLogEvent.ConnectionLost;
                }
            }

            if (SessionParametersSent &&
                Contains(line, "RemoveDriverClient: stop streaming") &&
                LineContainsSessionId(line, SessionId))
            {
                return PicoStreamingLogEvent.ConnectionLost;
            }

            if (SessionParametersSent &&
                Contains(line, "ConnectToPeerService: connect success"))
            {
                string newConnectionId = ExtractTokenValue(line, "conn_info {id= ", ',');
                string newConnectionType = ExtractConnectionType(line);
                string newDeviceId = ExtractTokenValue(line, "device_info {id= ", ',');
                if (!string.IsNullOrWhiteSpace(newConnectionId) &&
                    !string.IsNullOrWhiteSpace(ConnectionId) &&
                    IdentifiersEqual(newConnectionType, ConnectionType) &&
                    IdentifiersEqual(newDeviceId, DeviceId) &&
                    !string.Equals(
                        newConnectionId,
                        ConnectionId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    ReplacementConnectionId = newConnectionId;
                    return PicoStreamingLogEvent.ConnectionReplaced;
                }
            }

            return PicoStreamingLogEvent.None;
        }

        internal static bool ContainsCleanupConfirmation(
            string text,
            string sessionId,
            string nativeSessionHandle)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            var scanner = new PicoStreamingCleanupScanner(sessionId, nativeSessionHandle);
            using var reader = new StringReader(text);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (scanner.ProcessLine(line))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool LineContainsSessionId(string line, string sessionId)
        {
            return !string.IsNullOrWhiteSpace(sessionId) &&
                (Contains(line, $"session_id: \"{sessionId}\"") ||
                 Contains(line, $"session_id= {sessionId}"));
        }

        private static bool IdentifiersEqual(string left, string right)
        {
            return !string.IsNullOrWhiteSpace(left) &&
                !string.IsNullOrWhiteSpace(right) &&
                string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static string ExtractConnectionType(string line)
        {
            int connectionInfo = line.IndexOf(
                "conn_info {id= ",
                StringComparison.OrdinalIgnoreCase);
            return connectionInfo < 0
                ? null
                : ExtractTokenValue(line.Substring(connectionInfo), ",type= ", ',');
        }

        private static bool Contains(string value, string fragment)
        {
            return value.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractQuotedValue(string line, string marker)
        {
            int start = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            start += marker.Length;
            int end = line.IndexOf('"', start);
            return end > start ? line.Substring(start, end - start) : null;
        }

        private static string ExtractTokenValue(string line, string marker, char terminator)
        {
            int start = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            start += marker.Length;
            int end = line.IndexOf(terminator, start);
            if (end < 0)
            {
                end = line.Length;
            }

            string value = line.Substring(start, end - start).Trim();
            return value.Length == 0 ? null : value;
        }
    }

    [InitializeOnLoad]
    internal static class PicoOpenXRPreviewStreamWatchdog
    {
        private const string BaselinePathSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.LogPath.v1";
        private const string BaselineOffsetSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.LogOffset.v1";
        private const string ActiveLogPathSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.ActiveLogPath.v1";
        private const string ActiveSessionIdSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.ActiveSessionId.v1";
        private const string ActiveNativeHandleSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.ActiveNativeHandle.v1";
        private const string ActiveServiceIdentitySessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.ActiveServiceIdentity.v1";
        private const string ActiveStreamingReadySessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.ActiveStreamingReady.v1";
        private const string CleanupLogPathSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.CleanupLogPath.v1";
        private const string CleanupLogOffsetSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.CleanupLogOffset.v1";
        private const string CleanupSessionIdSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.CleanupSessionId.v1";
        private const string CleanupNativeHandleSessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.CleanupNativeHandle.v1";
        private const string CleanupServiceIdentitySessionKey =
            "SoraTools.PicoOpenXRPreview.StreamWatchdog.CleanupServiceIdentity.v1";
        private const double StartupPollIntervalSeconds = 0.25d;
        private const double DisconnectPollIntervalSeconds = 1d;
        private const double SlowStartupWarningSeconds = 10d;
        private const double StartupTimeoutSeconds = 35d;
        private const double ServiceResetWarningSeconds = 3d;
        private const double ServiceResetObservationTimeoutSeconds = 30d;
        private const int ReadBufferSize = 64 * 1024;
        private const int MaxBytesPerPoll = 256 * 1024;
        private const int MaxPartialLineLength = 64 * 1024;
        private const int CleanupRewindBytes = 256 * 1024;

        private static FileStream logStream;
        private static byte[] readBuffer;
        private static char[] charBuffer;
        private static Decoder utf8Decoder;
        private static string logPath;
        private static DateTime logCreationTimeUtc;
        private static string partialLine = string.Empty;
        private static PicoStreamingLogSession session;
        private static double startedAt;
        private static double nextPollAt;
        private static double failureDetectedAt;
        private static bool monitoring;
        private static bool streamingReady;
        private static bool slowStartupWarningLogged;
        private static bool failurePending;
        private static bool resetWaitWarningLogged;
        private static bool stopRequested;
        private static string failureReason;
        private static string persistedActiveSessionId;
        private static string persistedActiveNativeHandle;

        static PicoOpenXRPreviewStreamWatchdog()
        {
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= DisposeLogReader;
            AssemblyReloadEvents.beforeAssemblyReload += DisposeLogReader;
            EditorApplication.quitting -= DisposeLogReader;
            EditorApplication.quitting += DisposeLogReader;
            // A missing baseline while already in Play means startup monitoring completed before
            // this domain reload (or the script was imported mid-Play). Starting at the current EOF
            // would never see this session's first frame and would incorrectly stop healthy Play.
            if (ShouldStartMonitoring(
                    PicoOpenXRPreviewSettings.Enabled,
                    PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled,
                    EditorApplication.isPlaying,
                    HasArmedBaseline()))
            {
                EditorApplication.delayCall += StartMonitoring;
            }
        }

        internal static string StatusDetail { get; private set; } = "Idle.";

        internal static PicoStreamHealthState HealthState
        {
            get
            {
                if (!PicoOpenXRPreviewSettings.Enabled ||
                    !PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
                {
                    return PicoStreamHealthState.Disabled;
                }

                if (failurePending)
                {
                    return PicoStreamHealthState.Recovering;
                }

                if (monitoring)
                {
                    return streamingReady
                        ? PicoStreamHealthState.Streaming
                        : PicoStreamHealthState.Starting;
                }

                if (HasPendingCleanupEvidence)
                {
                    return PicoStreamHealthState.CleanupPending;
                }

                if (SessionState.GetBool(ActiveStreamingReadySessionKey, false) &&
                    EditorApplication.isPlaying)
                {
                    return PicoStreamHealthState.Streaming;
                }

                if (StatusDetail.StartsWith("Streaming.", StringComparison.Ordinal))
                {
                    return PicoStreamHealthState.Streaming;
                }

                if (StatusDetail.StartsWith("Armed", StringComparison.Ordinal))
                {
                    return PicoStreamHealthState.Armed;
                }

                if (StatusDetail.StartsWith("Failure:", StringComparison.Ordinal))
                {
                    return PicoStreamHealthState.Recovering;
                }

                if (StatusDetail.StartsWith("Failed:", StringComparison.Ordinal))
                {
                    return PicoStreamHealthState.Failed;
                }

                if (StatusDetail.StartsWith("Unconfirmed:", StringComparison.Ordinal) ||
                    StatusDetail.IndexOf("unavailable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    StatusDetail.IndexOf("could not", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return PicoStreamHealthState.Warning;
                }

                return PicoStreamHealthState.Idle;
            }
        }

        internal static bool IsMonitoring => monitoring;
        internal static bool HasOpenLogHandle => logStream != null;
        internal static int ManagedBufferBytes =>
            (readBuffer?.Length ?? 0) + ((charBuffer?.Length ?? 0) * sizeof(char));
        internal static string ActiveSessionId =>
            SessionState.GetString(ActiveSessionIdSessionKey, string.Empty);
        internal static string PendingCleanupSessionId =>
            SessionState.GetString(CleanupSessionIdSessionKey, string.Empty);

        internal static string ResourceStatusDetail
        {
            get
            {
                if (!monitoring)
                {
                    return "Released: 0 log handles, 0 watcher buffers, no Editor update callback.";
                }

                double frequency = streamingReady || failurePending ? 1d : 4d;
                int bufferKilobytes = (ManagedBufferBytes + 1023) / 1024;
                return
                    $"Active: {(HasOpenLogHandle ? 1 : 0)} log handle, about " +
                    $"{bufferKilobytes} KB managed read/decode buffers, {frequency:0.#} checks/sec.";
            }
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode)
            {
                PrepareForPlay();
                return;
            }

            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                StartMonitoring();
                return;
            }

            if (state == PlayModeStateChange.ExitingPlayMode)
            {
                ArmCleanupObservation();
                StopMonitoring(clearBaseline: true, preserveStatus: true);
                return;
            }

            if (state == PlayModeStateChange.EnteredEditMode)
            {
                StopMonitoring(clearBaseline: true, preserveStatus: stopRequested);
                stopRequested = false;
            }
        }

        private static void PrepareForPlay()
        {
            StopMonitoring(clearBaseline: true, preserveStatus: false);
            ClearActiveSessionEvidence();
            if (!PicoOpenXRPreviewSettings.Enabled ||
                !PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
            {
                return;
            }

            PicoPreviewPathResolution resolution =
                PicoOpenXRPreviewSettings.ResolveStreamingServiceLog();
            if (!resolution.HasPath || !File.Exists(resolution.Path))
            {
                StatusDetail = resolution.Detail ?? "ps_server.log was not found.";
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Stream watchdog is unavailable: " + StatusDetail);
                return;
            }

            try
            {
                long offset = new FileInfo(resolution.Path).Length;
                SessionState.SetString(BaselinePathSessionKey, resolution.Path);
                SessionState.SetString(
                    BaselineOffsetSessionKey,
                    offset.ToString(CultureInfo.InvariantCulture));
                StatusDetail = $"Armed at byte {offset} in {resolution.Path}.";
            }
            catch (Exception exception)
            {
                StatusDetail = exception.GetBaseException().Message;
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Could not arm the stream watchdog: " + StatusDetail);
            }
        }

        private static void StartMonitoring()
        {
            if (monitoring)
            {
                return;
            }

            if (!ShouldStartMonitoring(
                    PicoOpenXRPreviewSettings.Enabled,
                    PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled,
                    EditorApplication.isPlaying,
                    HasArmedBaseline()))
            {
                return;
            }

            string path = SessionState.GetString(BaselinePathSessionKey, string.Empty);
            long offset = ParseOffset(
                SessionState.GetString(BaselineOffsetSessionKey, string.Empty));
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                StatusDetail = "Streaming Service log is unavailable; watchdog monitoring was skipped.";
                return;
            }

            try
            {
                logStream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    ReadBufferSize,
                    FileOptions.SequentialScan);
                offset = offset > logStream.Length
                    ? 0L
                    : Math.Max(0L, offset);
                logStream.Seek(offset, SeekOrigin.Begin);
                logPath = path;
                logCreationTimeUtc = GetCreationTimeUtc(path);
                readBuffer = new byte[ReadBufferSize];
                charBuffer = new char[Encoding.UTF8.GetMaxCharCount(ReadBufferSize)];
                utf8Decoder = Encoding.UTF8.GetDecoder();
                partialLine = string.Empty;
                session = new PicoStreamingLogSession();
                startedAt = EditorApplication.timeSinceStartup;
                nextPollAt = 0d;
                failureDetectedAt = 0d;
                monitoring = true;
                streamingReady = false;
                slowStartupWarningLogged = false;
                failurePending = false;
                resetWaitWarningLogged = false;
                stopRequested = false;
                failureReason = null;
                persistedActiveSessionId = null;
                persistedActiveNativeHandle = null;
                StatusDetail = $"Waiting for this Play session in {path}.";
                EditorApplication.update -= Poll;
                EditorApplication.update += Poll;
            }
            catch (Exception exception)
            {
                StatusDetail = exception.GetBaseException().Message;
                DisposeLogReader();
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Could not start the stream watchdog: " + StatusDetail);
            }
        }

        private static void Poll()
        {
            if (!monitoring || !EditorApplication.isPlaying)
            {
                StopMonitoring(clearBaseline: false, preserveStatus: true);
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (now < nextPollAt)
            {
                return;
            }

            nextPollAt = now +
                (streamingReady || failurePending
                    ? DisconnectPollIntervalSeconds
                    : StartupPollIntervalSeconds);
            try
            {
                ReadAppendedLines();
            }
            catch (Exception exception)
            {
                StatusDetail = exception.GetBaseException().Message;
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Stream watchdog stopped reading the service log: " +
                    StatusDetail);
                StopMonitoring(clearBaseline: false, preserveStatus: true);
                return;
            }

            if (failurePending)
            {
                double resetWait = now - failureDetectedAt;
                if (!resetWaitWarningLogged && resetWait >= ServiceResetWarningSeconds)
                {
                    resetWaitWarningLogged = true;
                    Debug.LogWarning(
                        "[PICO OpenXR Preview] The active media connection failed, but PICO has " +
                        "not confirmed native session cleanup yet. Automatic Stop remains " +
                        "suppressed to avoid tearing down a blocked encoder.");
                }

                if (resetWait >= ServiceResetObservationTimeoutSeconds)
                {
                    StatusDetail =
                        "Failure: " + failureReason +
                        " Cleanup was not confirmed; automatic Stop was suppressed.";
                    Debug.LogError(
                        "[PICO OpenXR Preview] PICO media cleanup was not confirmed within " +
                        $"{ServiceResetObservationTimeoutSeconds:0} seconds. Automatic Stop was " +
                        "suppressed. Wake the headset and wait for PDC to become ready; if it " +
                        "does not recover, restart PDC/Streaming Service before stopping or " +
                        "starting another Preview session.");
                    StopMonitoring(clearBaseline: true, preserveStatus: true);
                }

                return;
            }

            if (streamingReady)
            {
                return;
            }

            double elapsed = now - startedAt;
            if (!slowStartupWarningLogged && elapsed >= SlowStartupWarningSeconds)
            {
                slowStartupWarningLogged = true;
                Debug.LogWarning(
                    "[PICO OpenXR Preview] PICO media startup has exceeded 10 seconds. " +
                    "The NVIDIA encoder or headset connection may be recovering. Automatic Stop " +
                    "requires explicit, session-matched failure and cleanup evidence.");
            }

            if (elapsed >= StartupTimeoutSeconds)
            {
                StatusDetail =
                    $"Unconfirmed: no acknowledged left/right eye stream was observed within " +
                    $"{StartupTimeoutSeconds:0} seconds.";
                Debug.LogWarning(
                    "[PICO OpenXR Preview] " + StatusDetail +
                    " Absence of a log event is not safe evidence for native teardown, so Play " +
                    "was left running and the startup watcher released its resources.");
                StopMonitoring(clearBaseline: true, preserveStatus: true);
            }
        }

        private static void ReadAppendedLines()
        {
            ReopenLogIfReplaced();
            if (logStream == null)
            {
                return;
            }

            if (logStream.Length < logStream.Position)
            {
                logStream.Seek(0L, SeekOrigin.Begin);
                utf8Decoder?.Reset();
                partialLine = string.Empty;
                StatusDetail = "The Streaming Service log was truncated; monitoring resumed from its beginning.";
            }

            int remainingBudget = MaxBytesPerPoll;
            while (remainingBudget > 0 && logStream.Position < logStream.Length)
            {
                int count = (int)Math.Min(
                    Math.Min((long)readBuffer.Length, logStream.Length - logStream.Position),
                    remainingBudget);
                int read = logStream.Read(readBuffer, 0, count);
                if (read <= 0)
                {
                    break;
                }

                remainingBudget -= read;
                int decoded = utf8Decoder.GetChars(
                    readBuffer,
                    0,
                    read,
                    charBuffer,
                    0,
                    flush: false);
                ConsumeText(new string(charBuffer, 0, decoded));
                if (!monitoring || logStream == null)
                {
                    return;
                }
            }
        }

        private static void ConsumeText(string text)
        {
            string combined = partialLine + text;
            int lineStart = 0;
            while (true)
            {
                int lineEnd = combined.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                {
                    break;
                }

                ProcessLogLine(combined.Substring(lineStart, lineEnd - lineStart).TrimEnd('\r'));
                if (!monitoring || session == null)
                {
                    partialLine = string.Empty;
                    return;
                }

                lineStart = lineEnd + 1;
            }

            partialLine = lineStart < combined.Length
                ? combined.Substring(lineStart)
                : string.Empty;
            if (partialLine.Length > MaxPartialLineLength)
            {
                // Service session-param lines are normally only a few KB. Retain a small suffix
                // for an ASCII marker split while preventing an unbounded malformed line.
                partialLine = partialLine.Substring(partialLine.Length - 4096);
            }
        }

        private static void ReopenLogIfReplaced()
        {
            if (logStream == null || string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath))
            {
                return;
            }

            DateTime currentCreationTime = GetCreationTimeUtc(logPath);
            if (currentCreationTime == DateTime.MinValue ||
                currentCreationTime == logCreationTimeUtc)
            {
                return;
            }

            var replacement = new FileStream(
                logPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                ReadBufferSize,
                FileOptions.SequentialScan);
            FileStream previous = logStream;
            logStream = replacement;
            logCreationTimeUtc = currentCreationTime;
            utf8Decoder?.Reset();
            partialLine = string.Empty;
            try
            {
                previous.Dispose();
            }
            catch
            {
                // The old file may already have been removed by log rotation.
            }

            StatusDetail = "The Streaming Service log was replaced; monitoring resumed from the new file.";
        }

        private static void ProcessLogLine(string line)
        {
            if (session == null)
            {
                return;
            }

            PicoStreamingLogEvent logEvent = session.ProcessLine(line);
            PersistActiveSessionEvidence();
            if (logEvent == PicoStreamingLogEvent.StreamingReady)
            {
                OnStreamingReady();
                return;
            }

            if (logEvent == PicoStreamingLogEvent.ConnectionLost)
            {
                BeginFailure(
                    $"Streaming Service removed the active media connection " +
                    $"'{session.ConnectionId ?? "unknown"}'.");
                return;
            }

            if (logEvent == PicoStreamingLogEvent.ConnectionReplaced)
            {
                BeginFailure(
                    $"The headset connection changed from '{session.ConnectionId}' to " +
                    $"'{session.ReplacementConnectionId}', but the active OpenXR media session cannot migrate.");
                return;
            }

            if (logEvent == PicoStreamingLogEvent.ServiceResetCompleted && failurePending)
            {
                RequestPlayStop("Streaming Service media cleanup completed.");
            }
        }

        private static void OnStreamingReady()
        {
            if (streamingReady)
            {
                return;
            }

            streamingReady = true;
            SessionState.SetBool(ActiveStreamingReadySessionKey, true);
            double elapsed = EditorApplication.timeSinceStartup - startedAt;
            StatusDetail =
                $"Streaming. Client={session.ClientId ?? "unknown"}, " +
                $"Session={session.SessionId ?? "unknown"}, " +
                $"Connection={session.ConnectionId ?? "unknown"}, " +
                $"peer acknowledged and both eye streams sent in {elapsed:F1}s.";
            Debug.Log("[PICO OpenXR Preview] " + StatusDetail);

            if (!PicoOpenXRPreviewSettings.MonitorStreamDisconnects)
            {
                StopMonitoring(clearBaseline: true, preserveStatus: true);
            }
        }

        private static void BeginFailure(string reason)
        {
            if (failurePending || stopRequested)
            {
                return;
            }

            failurePending = true;
            failureDetectedAt = EditorApplication.timeSinceStartup;
            resetWaitWarningLogged = false;
            failureReason = reason;
            StatusDetail = "Failure: " + reason;
            Debug.LogError(
                "[PICO OpenXR Preview] " + reason +
                " Waiting briefly for PICO media cleanup before stopping this invalid Play session.");
        }

        private static void RequestPlayStop(string cleanupDetail)
        {
            if (stopRequested)
            {
                return;
            }

            stopRequested = true;
            string reason = failureReason ?? "PICO media startup failed.";
            StatusDetail = "Failed: " + reason;
            StopMonitoring(clearBaseline: true, preserveStatus: true);
            // This path is reached only after a session-matched Reset event. Clearing the active
            // evidence prevents ExitingPlayMode from waiting for the same cleanup a second time.
            ClearActiveSessionEvidence();
            Debug.LogError(
                "[PICO OpenXR Preview] " + reason + " " + cleanupDetail +
                " Play Mode is being stopped; wait for PDC to show a ready headset before retrying.");
            EditorApplication.delayCall += StopPlayOnDelayCall;
        }

        private static void StopPlayOnDelayCall()
        {
            if (EditorApplication.isPlaying)
            {
                EditorApplication.isPlaying = false;
            }
        }

        private static void StopMonitoring(bool clearBaseline, bool preserveStatus)
        {
            EditorApplication.update -= Poll;
            monitoring = false;
            DisposeLogReader();
            session = null;
            partialLine = string.Empty;
            if (clearBaseline)
            {
                SessionState.EraseString(BaselinePathSessionKey);
                SessionState.EraseString(BaselineOffsetSessionKey);
            }

            if (!preserveStatus)
            {
                StatusDetail = "Idle.";
            }
        }

        private static void DisposeLogReader()
        {
            if (logStream != null)
            {
                try
                {
                    logStream.Dispose();
                }
                catch
                {
                    // The service may rotate or remove its log while Unity is reloading.
                }
            }

            logStream = null;
            readBuffer = null;
            charBuffer = null;
            utf8Decoder = null;
            logPath = null;
            logCreationTimeUtc = DateTime.MinValue;
        }

        internal static bool TryConfirmPreviousCleanup(out string error)
        {
            string path = SessionState.GetString(CleanupLogPathSessionKey, string.Empty);
            if (string.IsNullOrWhiteSpace(path))
            {
                error = null;
                return true;
            }

            string previousServiceIdentity = SessionState.GetString(
                CleanupServiceIdentitySessionKey,
                string.Empty);
            string currentServiceIdentity = GetStreamingServiceIdentity();
            if (!string.IsNullOrWhiteSpace(previousServiceIdentity) &&
                !string.IsNullOrWhiteSpace(currentServiceIdentity) &&
                !string.Equals(
                    previousServiceIdentity,
                    currentServiceIdentity,
                    StringComparison.Ordinal))
            {
                ClearCleanupEvidence();
                StatusDetail =
                    "The Streaming Service process restarted; the previous native media session no longer exists.";
                error = null;
                return true;
            }

            if (!File.Exists(path))
            {
                error =
                    $"The previous PICO media session cleanup cannot be verified because its " +
                    $"service log is unavailable: {path}. Restart PDC/Streaming Service before retrying.";
                return false;
            }

            string sessionId = SessionState.GetString(CleanupSessionIdSessionKey, string.Empty);
            string nativeHandle = SessionState.GetString(
                CleanupNativeHandleSessionKey,
                string.Empty);
            long offset = ParseOffset(
                SessionState.GetString(CleanupLogOffsetSessionKey, string.Empty));

            try
            {
                using var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    ReadBufferSize,
                    FileOptions.SequentialScan);
                if (offset > stream.Length)
                {
                    offset = 0L;
                }

                stream.Seek(offset, SeekOrigin.Begin);
                var scanner = new PicoStreamingCleanupScanner(sessionId, nativeHandle);
                using var reader = new StreamReader(
                    stream,
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true,
                    ReadBufferSize,
                    leaveOpen: true);
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (!scanner.ProcessLine(line))
                    {
                        continue;
                    }

                    ClearCleanupEvidence();
                    StatusDetail = "The previous PICO media session cleanup was confirmed.";
                    error = null;
                    return true;
                }

                error =
                    $"PICO has not confirmed cleanup of the previous media session " +
                    $"'{sessionId ?? "unknown"}'. Wait for PDC to become ready, then retry. " +
                    $"If this persists, restart PDC/Streaming Service before entering Play again.";
                return false;
            }
            catch (Exception exception)
            {
                error =
                    "The previous PICO media cleanup could not be verified: " +
                    exception.GetBaseException().Message;
                return false;
            }
        }

        private static void PersistActiveSessionEvidence()
        {
            if (session == null ||
                !session.SessionParametersSent ||
                string.IsNullOrWhiteSpace(session.SessionId) ||
                string.IsNullOrWhiteSpace(logPath))
            {
                return;
            }

            string nativeHandle = session.NativeSessionHandle ?? string.Empty;
            bool sameSession = string.Equals(
                    persistedActiveSessionId,
                    session.SessionId,
                    StringComparison.Ordinal);
            if (sameSession &&
                string.Equals(
                    persistedActiveNativeHandle,
                    nativeHandle,
                    StringComparison.Ordinal))
            {
                return;
            }

            persistedActiveSessionId = session.SessionId;
            persistedActiveNativeHandle = nativeHandle;
            SessionState.SetString(ActiveLogPathSessionKey, logPath);
            SessionState.SetString(ActiveSessionIdSessionKey, session.SessionId);
            SessionState.SetString(ActiveNativeHandleSessionKey, nativeHandle);
            if (!sameSession ||
                string.IsNullOrWhiteSpace(
                    SessionState.GetString(ActiveServiceIdentitySessionKey, string.Empty)))
            {
                SessionState.SetString(
                    ActiveServiceIdentitySessionKey,
                    GetStreamingServiceIdentity());
            }
        }

        private static void ArmCleanupObservation()
        {
            if (!PicoOpenXRPreviewSettings.Enabled ||
                !PicoOpenXRPreviewSettings.StreamHealthWatchdogEnabled)
            {
                ClearActiveSessionEvidence();
                return;
            }

            string path = SessionState.GetString(ActiveLogPathSessionKey, string.Empty);
            string sessionId = SessionState.GetString(ActiveSessionIdSessionKey, string.Empty);
            string nativeHandle = SessionState.GetString(
                ActiveNativeHandleSessionKey,
                string.Empty);
            string serviceIdentity = SessionState.GetString(
                ActiveServiceIdentitySessionKey,
                string.Empty);
            if (string.IsNullOrWhiteSpace(path) ||
                (string.IsNullOrWhiteSpace(sessionId) && string.IsNullOrWhiteSpace(nativeHandle)))
            {
                ClearActiveSessionEvidence();
                return;
            }

            long offset = Math.Max(0L, GetFileLength(path) - CleanupRewindBytes);
            SessionState.SetString(CleanupLogPathSessionKey, path);
            SessionState.SetString(
                CleanupLogOffsetSessionKey,
                offset.ToString(CultureInfo.InvariantCulture));
            SessionState.SetString(CleanupSessionIdSessionKey, sessionId);
            SessionState.SetString(CleanupNativeHandleSessionKey, nativeHandle);
            SessionState.SetString(
                CleanupServiceIdentitySessionKey,
                serviceIdentity);
            StatusDetail = $"Waiting to confirm cleanup of media session {sessionId}.";
            ClearActiveSessionEvidence();
        }

        private static void ClearActiveSessionEvidence()
        {
            persistedActiveSessionId = null;
            persistedActiveNativeHandle = null;
            SessionState.EraseString(ActiveLogPathSessionKey);
            SessionState.EraseString(ActiveSessionIdSessionKey);
            SessionState.EraseString(ActiveNativeHandleSessionKey);
            SessionState.EraseString(ActiveServiceIdentitySessionKey);
            SessionState.EraseBool(ActiveStreamingReadySessionKey);
        }

        private static void ClearCleanupEvidence()
        {
            SessionState.EraseString(CleanupLogPathSessionKey);
            SessionState.EraseString(CleanupLogOffsetSessionKey);
            SessionState.EraseString(CleanupSessionIdSessionKey);
            SessionState.EraseString(CleanupNativeHandleSessionKey);
            SessionState.EraseString(CleanupServiceIdentitySessionKey);
        }

        internal static bool HasPendingCleanupEvidence =>
            !string.IsNullOrWhiteSpace(
                SessionState.GetString(CleanupLogPathSessionKey, string.Empty));

        internal static bool ShouldStartMonitoring(
            bool previewEnabled,
            bool watchdogEnabled,
            bool isPlaying,
            bool hasArmedBaseline)
        {
            return previewEnabled && watchdogEnabled && isPlaying && hasArmedBaseline;
        }

        internal static void ClearPreviousCleanupGate()
        {
            ClearCleanupEvidence();
            StatusDetail = "The previous cleanup gate was cleared manually.";
        }

        private static long ParseOffset(string value)
        {
            return long.TryParse(
                value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out long offset)
                ? Math.Max(0L, offset)
                : 0L;
        }

        private static DateTime GetCreationTimeUtc(string path)
        {
            try
            {
                return string.IsNullOrWhiteSpace(path) || !File.Exists(path)
                    ? DateTime.MinValue
                    : File.GetCreationTimeUtc(path);
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        private static string GetStreamingServiceIdentity()
        {
            var identities = new List<string>();
            System.Diagnostics.Process[] processes;
            try
            {
                processes = System.Diagnostics.Process.GetProcessesByName("ps_server");
            }
            catch
            {
                return string.Empty;
            }

            foreach (System.Diagnostics.Process process in processes)
            {
                try
                {
                    string identity = process.Id.ToString(CultureInfo.InvariantCulture);
                    try
                    {
                        identity += ":" + process.StartTime
                            .ToUniversalTime()
                            .Ticks
                            .ToString(CultureInfo.InvariantCulture);
                    }
                    catch
                    {
                        // A service process can expose its PID while denying StartTime metadata.
                    }

                    identities.Add(identity);
                }
                catch
                {
                    // Process may exit or deny metadata access while the snapshot is built.
                }
                finally
                {
                    process.Dispose();
                }
            }

            identities.Sort(StringComparer.Ordinal);
            return string.Join(";", identities);
        }

        private static bool HasArmedBaseline()
        {
            return !string.IsNullOrWhiteSpace(
                SessionState.GetString(BaselinePathSessionKey, string.Empty));
        }

        private static long GetFileLength(string path)
        {
            try
            {
                return string.IsNullOrWhiteSpace(path) || !File.Exists(path)
                    ? 0L
                    : new FileInfo(path).Length;
            }
            catch
            {
                return 0L;
            }
        }
    }
}
