#if UNITY_EDITOR_WIN

using System;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.InputSystem.Utilities;
using UnityEngine.XR;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Hands.Gestures;
using UnityEngine.XR.Hands.OpenXR;
using UnityEngine.XR.OpenXR;
using HandInteraction = UnityEngine.XR.OpenXR.Features.Interactions.HandInteractionProfile.HandInteraction;
using NewInputSystem = UnityEngine.InputSystem.InputSystem;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    /// <summary>
    /// PICO Preview 抓握输入设备：
    /// 只向 Input System 提供抓握值和抓握状态，避免参与 XR 手部姿态输入仲裁。
    /// </summary>
    [InputControlLayout(
        stateType = typeof(PicoPreviewGraspState),
        displayName = "PICO Preview Grasp Hand",
        commonUsages = new[] { "LeftHand", "RightHand" })]
    internal sealed class PicoPreviewGraspHand : UnityEngine.InputSystem.InputDevice
    {
        public AxisControl graspValue { get; private set; }
        public ButtonControl graspFirm { get; private set; }
        public ButtonControl graspReady { get; private set; }

        protected override void FinishSetup()
        {
            base.FinishSetup();
            graspValue = GetChildControl<AxisControl>("graspValue");
            graspFirm = GetChildControl<ButtonControl>("graspFirm");
            graspReady = GetChildControl<ButtonControl>("graspReady");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PicoPreviewGraspState : IInputStateTypeInfo
    {
        public FourCC format => new FourCC('P', 'G', 'R', 'P');

        [InputControl(name = "graspValue", layout = "Axis")]
        public float graspValue;

        [InputControl(name = "graspFirm", layout = "Button")]
        public float graspFirm;

        [InputControl(name = "graspReady", layout = "Button")]
        public float graspReady;
    }

    [InitializeOnLoad]
    internal static class PicoOpenXRPreviewPinchFallback
    {
        private const string PreviewRuntimeName = "PicoPreviewXRRuntime";
        private const double SubsystemPollIntervalSeconds = 0.25d;
        private const int MaxDeviceCreationAttempts = 3;
        private const double DeviceCreationRetrySeconds = 0.5d;
        private const double NativeAimProbeIntervalSeconds = 1d;
        private const double MinimumNativeAimProbeIntervalSeconds = 0.25d;
        private const double DeviceChangeDebounceSeconds = 0.1d;
        private const float PinchFlagThreshold = 0.99f;
        private const float GraspFirmPressThreshold = 0.65f;
        private const float GraspFirmReleaseThreshold = 0.45f;
        private const string LeftOwnedDeviceSessionKey =
            "SoraTools.PicoOpenXRPreview.PinchFallback.LeftDeviceId";
        private const string RightOwnedDeviceSessionKey =
            "SoraTools.PicoOpenXRPreview.PinchFallback.RightDeviceId";
        private const string LeftOwnedInteractionSessionKey =
            "SoraTools.PicoOpenXRPreview.GraspFallback.LeftDeviceId";
        private const string RightOwnedInteractionSessionKey =
            "SoraTools.PicoOpenXRPreview.GraspFallback.RightDeviceId";

        private static readonly XRHandFingerID[] GraspFingers =
        {
            XRHandFingerID.Index,
            XRHandFingerID.Middle,
            XRHandFingerID.Ring,
            XRHandFingerID.Little,
        };

        private static XRHandSubsystem activeSubsystem;
        private static XRHandDevice orderedAfterLeftHandDevice;
        private static XRHandDevice orderedAfterRightHandDevice;
        private static MetaAimHand ownedLeftHand;
        private static MetaAimHand ownedRightHand;
        private static PicoPreviewGraspHand ownedLeftInteraction;
        private static PicoPreviewGraspHand ownedRightInteraction;
        private static int leftCreationAttempts;
        private static int rightCreationAttempts;
        private static int leftInteractionCreationAttempts;
        private static int rightInteractionCreationAttempts;
        private static double leftCreationRetryTime;
        private static double rightCreationRetryTime;
        private static double leftInteractionCreationRetryTime;
        private static double rightInteractionCreationRetryTime;
        private static double nextSubsystemPollTime;
        private static double nextNativeAimProbeTime;
        private static double lastNativeAimProbeTime = double.NegativeInfinity;
        private static bool cachedNativeLeftAim;
        private static bool cachedNativeRightAim;
        private static bool cachedNativeLeftInteraction;
        private static bool cachedNativeRightInteraction;
        private static bool nativeAimCacheValid;
        private static bool suppressDeviceChangeNotifications;
        private static bool leftGraspFirm;
        private static bool rightGraspFirm;
        private static bool leftGripRotationFallbackLogged;
        private static bool rightGripRotationFallbackLogged;
        private static int handsUpdateLogCount;
        private static bool sessionStarted;
        private static bool previewEnabled;

        static PicoOpenXRPreviewPinchFallback()
        {
            NewInputSystem.RegisterLayout<PicoPreviewGraspHand>();
            previewEnabled = PicoOpenXRPreviewSettings.Enabled;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            PicoOpenXRPreviewSettings.Changed -= OnSettingsChanged;
            PicoOpenXRPreviewSettings.Changed += OnSettingsChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= StopSession;
            AssemblyReloadEvents.beforeAssemblyReload += StopSession;
            EditorApplication.quitting -= StopSession;
            EditorApplication.quitting += StopSession;
            HandTracking.destroyingSubsystem -= OnDestroyingHandSubsystem;
            HandTracking.destroyingSubsystem += OnDestroyingHandSubsystem;

            if (previewEnabled && EditorApplication.isPlaying)
            {
                EditorApplication.delayCall += BeginSession;
            }
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                BeginSession();
                return;
            }

            if (state == PlayModeStateChange.ExitingPlayMode ||
                state == PlayModeStateChange.EnteredEditMode)
            {
                StopSession();
            }
        }

        private static void BeginSession()
        {
            if (!previewEnabled || !EditorApplication.isPlaying || sessionStarted)
            {
                return;
            }

            StopSession();
            sessionStarted = true;
            leftGripRotationFallbackLogged = false;
            rightGripRotationFallbackLogged = false;
            handsUpdateLogCount = 0;
            Debug.Log("[DEBUG-pico-grip-session] Pinch fallback session started.");
            ResetCreationRetries();
            RecoverOwnedHands();
            RemoveLegacyOwnedInteractions();
            RecoverOwnedInteractions();
            ResetNativeAimCache();
            nextSubsystemPollTime = 0d;
            NewInputSystem.onDeviceChange -= OnInputDeviceChange;
            NewInputSystem.onDeviceChange += OnInputDeviceChange;
            EditorApplication.update -= MaintainSession;
            EditorApplication.update += MaintainSession;
            MaintainSession();
        }

        private static void MaintainSession()
        {
            if (!previewEnabled || !EditorApplication.isPlaying)
            {
                StopSession();
                return;
            }

            if (EditorApplication.timeSinceStartup < nextSubsystemPollTime)
            {
                return;
            }

            nextSubsystemPollTime =
                EditorApplication.timeSinceStartup + SubsystemPollIntervalSeconds;
            if (!TryGetRuntimeName(out string runtimeName))
            {
                return;
            }

            if (!string.Equals(runtimeName, PreviewRuntimeName, StringComparison.Ordinal))
            {
                StopSession();
                return;
            }

            // 只接标准 OpenXR HandTracking，绝不回接仍安装着的 Live Preview Provider。
            XRHandSubsystem runningSubsystem = HandTracking.subsystem;
            if (runningSubsystem != null && !runningSubsystem.running)
            {
                runningSubsystem = null;
            }

            if (ReferenceEquals(runningSubsystem, activeSubsystem))
            {
                return;
            }

            bool replacingSubsystem = activeSubsystem != null;
            DetachSubsystem();
            if (replacingSubsystem)
            {
                RemoveOwnedHands();
            }

            ResetCreationRetries();
            activeSubsystem = runningSubsystem;
            if (activeSubsystem != null)
            {
                activeSubsystem.updatedHands -= OnUpdatedHands;
                activeSubsystem.updatedHands += OnUpdatedHands;
                Debug.Log(
                    $"[DEBUG-pico-grip-session] Attached to {activeSubsystem.GetType().FullName}; " +
                    $"running={activeSubsystem.running}.");
            }
        }

        private static void OnSettingsChanged()
        {
            previewEnabled = PicoOpenXRPreviewSettings.Enabled;
            if (!previewEnabled)
            {
                StopSession();
                return;
            }

            if (EditorApplication.isPlaying)
            {
                EditorApplication.delayCall += BeginSession;
            }
        }

        private static bool TryGetRuntimeName(out string runtimeName)
        {
            try
            {
                runtimeName = OpenXRRuntime.name;
                return !string.IsNullOrWhiteSpace(runtimeName);
            }
            catch
            {
                runtimeName = null;
                return false;
            }
        }

        private static void OnUpdatedHands(
            XRHandSubsystem subsystem,
            XRHandSubsystem.UpdateSuccessFlags successFlags,
            XRHandSubsystem.UpdateType updateType)
        {
            if (!ReferenceEquals(subsystem, activeSubsystem))
            {
                return;
            }

            EnsureUpdatedHandsCallbackOrder();

            if (handsUpdateLogCount < 3)
            {
                Debug.Log(
                    $"[DEBUG-pico-grip-flags] updateType={updateType}, flags={successFlags}, " +
                    $"leftTracked={subsystem.leftHand.isTracked}, " +
                    $"rightTracked={subsystem.rightHand.isTracked}, " +
                    $"leftDevice={XRHandDevice.leftHand != null}, " +
                    $"rightDevice={XRHandDevice.rightHand != null}.");
                handsUpdateLogCount++;
            }

            const XRHandSubsystem.UpdateSuccessFlags LeftHandData =
                XRHandSubsystem.UpdateSuccessFlags.LeftHandRootPose |
                XRHandSubsystem.UpdateSuccessFlags.LeftHandJoints;
            const XRHandSubsystem.UpdateSuccessFlags RightHandData =
                XRHandSubsystem.UpdateSuccessFlags.RightHandRootPose |
                XRHandSubsystem.UpdateSuccessFlags.RightHandJoints;
            const XRHandSubsystem.UpdateSuccessFlags LeftHandJoints =
                XRHandSubsystem.UpdateSuccessFlags.LeftHandJoints;
            const XRHandSubsystem.UpdateSuccessFlags RightHandJoints =
                XRHandSubsystem.UpdateSuccessFlags.RightHandJoints;

            // 首个完整关节帧说明 OpenXR Hands 与 Input System 都已完成初始化，此时创建设备最稳妥。
            if ((successFlags & LeftHandData) == LeftHandData ||
                (successFlags & RightHandData) == RightHandData)
            {
                EnsureVirtualHands();
            }

            // PICO Preview 的 Palm Rotation 恒为单位旋转，改用有效的 Wrist Rotation 驱动抓取姿态。
            if ((successFlags & LeftHandJoints) == LeftHandJoints)
            {
                UpdateGripRotationFromWrist(
                    XRHandDevice.leftHand,
                    subsystem.leftHand,
                    "Left",
                    ref leftGripRotationFallbackLogged);
            }

            if ((successFlags & RightHandJoints) == RightHandJoints)
            {
                UpdateGripRotationFromWrist(
                    XRHandDevice.rightHand,
                    subsystem.rightHand,
                    "Right",
                    ref rightGripRotationFallbackLogged);
            }

            if (updateType != XRHandSubsystem.UpdateType.Dynamic)
            {
                return;
            }

            UpdateOwnedHand(
                ownedLeftHand,
                subsystem.leftHand,
                subsystem.leftHandCommonGestures);
            UpdateOwnedHand(
                ownedRightHand,
                subsystem.rightHand,
                subsystem.rightHandCommonGestures);
            UpdateOwnedInteraction(
                ownedLeftInteraction,
                subsystem.leftHand,
                subsystem.leftHandCommonGestures,
                ref leftGraspFirm);
            UpdateOwnedInteraction(
                ownedRightInteraction,
                subsystem.rightHand,
                subsystem.rightHandCommonGestures,
                ref rightGraspFirm);
        }

        private static void EnsureUpdatedHandsCallbackOrder()
        {
            XRHandDevice leftHandDevice = XRHandDevice.leftHand;
            XRHandDevice rightHandDevice = XRHandDevice.rightHand;
            if (ReferenceEquals(leftHandDevice, orderedAfterLeftHandDevice) &&
                ReferenceEquals(rightHandDevice, orderedAfterRightHandDevice))
            {
                return;
            }

            // XR Hands 在首帧回调后才订阅设备更新；重新订阅确保 Wrist fallback 最后写入。
            activeSubsystem.updatedHands -= OnUpdatedHands;
            activeSubsystem.updatedHands += OnUpdatedHands;
            orderedAfterLeftHandDevice = leftHandDevice;
            orderedAfterRightHandDevice = rightHandDevice;
        }

        private static void UpdateGripRotationFromWrist(
            XRHandDevice device,
            XRHand hand,
            string handName,
            ref bool fallbackLogged)
        {
            if (device == null || !device.added)
            {
                return;
            }

            if (hand.GetJoint(XRHandJointID.Wrist).TryGetPose(out Pose wristPose))
            {
                // isTracked 是位域控件，必须排队写入；直接 InputState.Change 会中断整帧手势更新。
                NewInputSystem.QueueDeltaStateEvent(device.isTracked, true);
                NewInputSystem.QueueDeltaStateEvent(
                    device.trackingState,
                    InputTrackingState.Position | InputTrackingState.Rotation);
                InputState.Change(device.gripRotation, wristPose.rotation);
                if (!fallbackLogged)
                {
                    Debug.Log(
                        $"[DEBUG-pico-grip-rotation] {handName} Wrist Rotation is now driving " +
                        "XRHandDevice.gripRotation.");
                    fallbackLogged = true;
                }
            }
        }

        private static void EnsureVirtualHands()
        {
            double currentTime = EditorApplication.timeSinceStartup;
            bool probeDue = IsNativeAimProbeDue(currentTime);
            bool leftRetryDue = IsCreationAttemptDue(
                cachedNativeLeftAim,
                ownedLeftHand,
                leftCreationAttempts,
                leftCreationRetryTime,
                currentTime);
            bool rightRetryDue = IsCreationAttemptDue(
                cachedNativeRightAim,
                ownedRightHand,
                rightCreationAttempts,
                rightCreationRetryTime,
                currentTime);
            bool leftInteractionRetryDue = IsCreationAttemptDue(
                cachedNativeLeftInteraction,
                ownedLeftInteraction,
                leftInteractionCreationAttempts,
                leftInteractionCreationRetryTime,
                currentTime);
            bool rightInteractionRetryDue = IsCreationAttemptDue(
                cachedNativeRightInteraction,
                ownedRightInteraction,
                rightInteractionCreationAttempts,
                rightInteractionCreationRetryTime,
                currentTime);
            if (!probeDue &&
                !leftRetryDue &&
                !rightRetryDue &&
                !leftInteractionRetryDue &&
                !rightInteractionRetryDue)
            {
                return;
            }

            if (probeDue)
            {
                bool previousCacheValid = nativeAimCacheValid;
                bool previousNativeLeftAim = cachedNativeLeftAim;
                bool previousNativeRightAim = cachedNativeRightAim;
                bool previousNativeLeftInteraction = cachedNativeLeftInteraction;
                bool previousNativeRightInteraction = cachedNativeRightInteraction;
                RefreshNativeAimCache(currentTime);
                if (previousCacheValid &&
                    (previousNativeLeftAim != cachedNativeLeftAim ||
                     previousNativeRightAim != cachedNativeRightAim ||
                     previousNativeLeftInteraction != cachedNativeLeftInteraction ||
                     previousNativeRightInteraction != cachedNativeRightInteraction))
                {
                    ResetCreationRetries();
                }
            }

            bool createdLeft = false;
            if (cachedNativeLeftAim)
            {
                RemoveOwnedHand(ref ownedLeftHand, LeftOwnedDeviceSessionKey);
            }
            else
            {
                createdLeft = EnsureVirtualHand(
                    InputDeviceCharacteristics.Left,
                    ref ownedLeftHand,
                    ref leftCreationAttempts,
                    ref leftCreationRetryTime);
            }

            bool createdRight = false;
            if (cachedNativeRightAim)
            {
                RemoveOwnedHand(ref ownedRightHand, RightOwnedDeviceSessionKey);
            }
            else
            {
                createdRight = EnsureVirtualHand(
                    InputDeviceCharacteristics.Right,
                    ref ownedRightHand,
                    ref rightCreationAttempts,
                    ref rightCreationRetryTime);
            }

            if (createdLeft || createdRight)
            {
                Debug.Log(
                    "[PICO OpenXR Preview] Enabled joint-derived MetaAimHand input for " +
                    $"{(createdLeft ? "left" : string.Empty)}" +
                    $"{(createdLeft && createdRight ? " and " : string.Empty)}" +
                    $"{(createdRight ? "right" : string.Empty)} hand. " +
                    "Existing XRI Select and UI Press actions will consume the synthesized pinch values.");
            }

            bool createdLeftInteraction = false;
            if (cachedNativeLeftInteraction)
            {
                RemoveOwnedInteraction(
                    ref ownedLeftInteraction,
                    LeftOwnedInteractionSessionKey,
                    ref leftGraspFirm);
            }
            else
            {
                createdLeftInteraction = EnsureVirtualInteraction(
                    InputDeviceCharacteristics.Left,
                    ref ownedLeftInteraction,
                    ref leftInteractionCreationAttempts,
                    ref leftInteractionCreationRetryTime);
            }

            bool createdRightInteraction = false;
            if (cachedNativeRightInteraction)
            {
                RemoveOwnedInteraction(
                    ref ownedRightInteraction,
                    RightOwnedInteractionSessionKey,
                    ref rightGraspFirm);
            }
            else
            {
                createdRightInteraction = EnsureVirtualInteraction(
                    InputDeviceCharacteristics.Right,
                    ref ownedRightInteraction,
                    ref rightInteractionCreationAttempts,
                    ref rightInteractionCreationRetryTime);
            }

            if (createdLeftInteraction || createdRightInteraction)
            {
                Debug.Log(
                    "[PICO OpenXR Preview] Enabled isolated joint-derived grasp input for " +
                    $"{(createdLeftInteraction ? "left" : string.Empty)}" +
                    $"{(createdLeftInteraction && createdRightInteraction ? " and " : string.Empty)}" +
                    $"{(createdRightInteraction ? "right" : string.Empty)} hand. " +
                    "Existing XRI Select actions will consume the synthesized grasp values.");
            }
        }

        private static bool EnsureVirtualInteraction(
            InputDeviceCharacteristics handedness,
            ref PicoPreviewGraspHand ownedInteraction,
            ref int creationAttempts,
            ref double creationRetryTime)
        {
            if (ownedInteraction != null && ownedInteraction.added)
            {
                return false;
            }

            if (ownedInteraction != null)
            {
                SessionState.EraseInt(GetOwnedInteractionSessionKey(handedness));
                ownedInteraction = null;
            }

            if (FindExistingInteraction(handedness) != null)
            {
                creationAttempts = 0;
                creationRetryTime = 0d;
                return false;
            }

            if (creationAttempts >= MaxDeviceCreationAttempts ||
                EditorApplication.timeSinceStartup < creationRetryTime)
            {
                return false;
            }

            try
            {
                bool previousSuppression = suppressDeviceChangeNotifications;
                suppressDeviceChangeNotifications = true;
                try
                {
                    string handName = handedness == InputDeviceCharacteristics.Left
                        ? "PICO Preview Synthesized Left Hand Interaction"
                        : "PICO Preview Synthesized Right Hand Interaction";
                    ownedInteraction = NewInputSystem.AddDevice<PicoPreviewGraspHand>(handName);
                    NewInputSystem.SetDeviceUsage(
                        ownedInteraction,
                        handedness == InputDeviceCharacteristics.Left
                            ? UnityEngine.InputSystem.CommonUsages.LeftHand
                            : UnityEngine.InputSystem.CommonUsages.RightHand);
                }
                finally
                {
                    suppressDeviceChangeNotifications = previousSuppression;
                }

                SessionState.SetInt(
                    GetOwnedInteractionSessionKey(handedness),
                    ownedInteraction.deviceId);
                creationAttempts = 0;
                creationRetryTime = 0d;
                return true;
            }
            catch (Exception exception)
            {
                if (ownedInteraction != null)
                {
                    bool discardedGraspFirm = false;
                    RemoveOwnedInteraction(
                        ref ownedInteraction,
                        GetOwnedInteractionSessionKey(handedness),
                        ref discardedGraspFirm);
                }

                creationAttempts++;
                creationRetryTime = EditorApplication.timeSinceStartup +
                    DeviceCreationRetrySeconds * Math.Pow(2d, creationAttempts - 1);
                string message =
                    $"[PICO OpenXR Preview] Failed to create the {handedness} grasp input device " +
                    $"(attempt {creationAttempts}/{MaxDeviceCreationAttempts}): " +
                    exception.GetBaseException().Message;
                if (creationAttempts >= MaxDeviceCreationAttempts)
                {
                    Debug.LogError(message);
                }
                else
                {
                    Debug.LogWarning(message);
                }

                return false;
            }
        }

        private static bool EnsureVirtualHand(
            InputDeviceCharacteristics handedness,
            ref MetaAimHand ownedHand,
            ref int creationAttempts,
            ref double creationRetryTime)
        {
            if (ownedHand != null && ownedHand.added)
            {
                return false;
            }

            if (ownedHand != null)
            {
                ClearStaticHandIfOwned(ownedHand);
                SessionState.EraseInt(GetOwnedDeviceSessionKey(handedness));
                ownedHand = null;
            }

            MetaAimHand existingHand = FindExistingHand(handedness);
            if (existingHand != null)
            {
                creationAttempts = 0;
                creationRetryTime = 0d;
                return false;
            }

            if (creationAttempts >= MaxDeviceCreationAttempts ||
                EditorApplication.timeSinceStartup < creationRetryTime)
            {
                return false;
            }

            try
            {
                bool previousSuppression = suppressDeviceChangeNotifications;
                suppressDeviceChangeNotifications = true;
                try
                {
                    ownedHand = MetaAimHand.CreateHand(handedness);
                }
                finally
                {
                    suppressDeviceChangeNotifications = previousSuppression;
                }

                if (ownedHand == null)
                {
                    throw new InvalidOperationException(
                        $"Input System did not create a MetaAimHand for {handedness}.");
                }

                SetStaticHand(handedness, ownedHand);
                SessionState.SetInt(
                    GetOwnedDeviceSessionKey(handedness),
                    ownedHand.deviceId);
                creationAttempts = 0;
                creationRetryTime = 0d;
                return true;
            }
            catch (Exception exception)
            {
                if (ownedHand != null)
                {
                    RemoveOwnedHand(
                        ref ownedHand,
                        GetOwnedDeviceSessionKey(handedness));
                }

                creationAttempts++;
                creationRetryTime = EditorApplication.timeSinceStartup +
                    DeviceCreationRetrySeconds * Math.Pow(2d, creationAttempts - 1);
                string message =
                    $"[PICO OpenXR Preview] Failed to create the {handedness} pinch input device " +
                    $"(attempt {creationAttempts}/{MaxDeviceCreationAttempts}): " +
                    exception.GetBaseException().Message;
                if (creationAttempts >= MaxDeviceCreationAttempts)
                {
                    Debug.LogError(message);
                }
                else
                {
                    Debug.LogWarning(message);
                }

                return false;
            }
        }

        private static bool HasNativeAimInput(
            InputDeviceCharacteristics handedness,
            UnityEngine.InputSystem.InputDevice ignoredDevice = null)
        {
            ProbeNativeAimInputs(
                ignoredDevice,
                out bool hasNativeLeftAim,
                out bool hasNativeRightAim,
                out _,
                out _);
            return handedness == InputDeviceCharacteristics.Left
                ? hasNativeLeftAim
                : hasNativeRightAim;
        }

        private static bool IsNativeAimProbeDue(double currentTime)
        {
            return !nativeAimCacheValid || currentTime >= nextNativeAimProbeTime;
        }

        private static bool IsCreationAttemptDue(
            bool hasNativeAim,
            UnityEngine.InputSystem.InputDevice ownedHand,
            int creationAttempts,
            double creationRetryTime,
            double currentTime)
        {
            if (hasNativeAim ||
                (ownedHand != null && ownedHand.added) ||
                creationAttempts >= MaxDeviceCreationAttempts)
            {
                return false;
            }

            return creationAttempts == 0 || currentTime >= creationRetryTime;
        }

        private static void RefreshNativeAimCache(double currentTime)
        {
            // 缓存固定为左右手 Aim/Interaction 四个布尔值，避免热插拔后持有无界设备状态。
            ProbeNativeAimInputs(
                null,
                out cachedNativeLeftAim,
                out cachedNativeRightAim,
                out cachedNativeLeftInteraction,
                out cachedNativeRightInteraction);
            nativeAimCacheValid = true;
            lastNativeAimProbeTime = currentTime;
            nextNativeAimProbeTime = currentTime + NativeAimProbeIntervalSeconds;
        }

        private static void ProbeNativeAimInputs(
            UnityEngine.InputSystem.InputDevice ignoredDevice,
            out bool hasNativeLeftAim,
            out bool hasNativeRightAim,
            out bool hasNativeLeftInteraction,
            out bool hasNativeRightInteraction)
        {
            hasNativeLeftAim = false;
            hasNativeRightAim = false;
            hasNativeLeftInteraction = false;
            hasNativeRightInteraction = false;
            foreach (UnityEngine.InputSystem.InputDevice device in NewInputSystem.devices)
            {
                if (!device.added ||
                    ReferenceEquals(device, ignoredDevice) ||
                    IsOwnedInputDevice(device))
                {
                    continue;
                }

                string product = device.description.product ?? string.Empty;
                string layout = device.layout ?? string.Empty;
                bool isHandInteraction = device is HandInteraction ||
                    layout.Equals("HandInteraction", StringComparison.OrdinalIgnoreCase);
                if (!(device is MetaAimHand) &&
                    !isHandInteraction &&
                    product.IndexOf("Pico Aim Hand Tracking", StringComparison.OrdinalIgnoreCase) < 0 &&
                    layout.IndexOf("PicoAimHand", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                GetDeviceHandedness(device, out bool isLeftHand, out bool isRightHand);
                hasNativeLeftAim |= isLeftHand;
                hasNativeRightAim |= isRightHand;
                if (isHandInteraction)
                {
                    hasNativeLeftInteraction |= isLeftHand;
                    hasNativeRightInteraction |= isRightHand;
                }

                if (hasNativeLeftAim &&
                    hasNativeRightAim &&
                    hasNativeLeftInteraction &&
                    hasNativeRightInteraction)
                {
                    return;
                }
            }
        }

        private static void GetDeviceHandedness(
            UnityEngine.InputSystem.InputDevice device,
            out bool isLeftHand,
            out bool isRightHand)
        {
            isLeftHand = false;
            isRightHand = false;
            foreach (UnityEngine.InputSystem.Utilities.InternedString usage in device.usages)
            {
                isLeftHand |= usage == UnityEngine.InputSystem.CommonUsages.LeftHand;
                isRightHand |= usage == UnityEngine.InputSystem.CommonUsages.RightHand;
            }

            if (isLeftHand || isRightHand)
            {
                return;
            }

            string capabilities = device.description.capabilities;
            if (string.IsNullOrWhiteSpace(capabilities))
            {
                return;
            }

            try
            {
                UnityEngine.InputSystem.XR.XRDeviceDescriptor descriptor =
                    UnityEngine.InputSystem.XR.XRDeviceDescriptor.FromJson(capabilities);
                if (descriptor != null)
                {
                    isLeftHand =
                        (descriptor.characteristics & InputDeviceCharacteristics.Left) != 0;
                    isRightHand =
                        (descriptor.characteristics & InputDeviceCharacteristics.Right) != 0;
                }
            }
            catch
            {
                // 无效 capabilities 只代表该设备不能参与原生 Aim 判定。
            }
        }

        private static void OnInputDeviceChange(
            UnityEngine.InputSystem.InputDevice device,
            UnityEngine.InputSystem.InputDeviceChange change)
        {
            if (!sessionStarted || suppressDeviceChangeNotifications)
            {
                return;
            }

            double currentTime = EditorApplication.timeSinceStartup;
            if (nativeAimCacheValid)
            {
                nextNativeAimProbeTime = Math.Min(
                    nextNativeAimProbeTime,
                    Math.Max(
                    currentTime + DeviceChangeDebounceSeconds,
                    lastNativeAimProbeTime + MinimumNativeAimProbeIntervalSeconds));
            }
        }

        private static void ResetNativeAimCache()
        {
            cachedNativeLeftAim = false;
            cachedNativeRightAim = false;
            cachedNativeLeftInteraction = false;
            cachedNativeRightInteraction = false;
            nativeAimCacheValid = false;
            nextNativeAimProbeTime = 0d;
            lastNativeAimProbeTime = double.NegativeInfinity;
        }

        private static bool IsOwnedInputDevice(UnityEngine.InputSystem.InputDevice device)
        {
            return ReferenceEquals(device, ownedLeftHand) ||
                ReferenceEquals(device, ownedRightHand) ||
                ReferenceEquals(device, ownedLeftInteraction) ||
                ReferenceEquals(device, ownedRightInteraction);
        }

        private static bool HasHandedness(
            UnityEngine.InputSystem.InputDevice device,
            InputDeviceCharacteristics handedness)
        {
            GetDeviceHandedness(device, out bool isLeftHand, out bool isRightHand);
            return handedness == InputDeviceCharacteristics.Left
                ? isLeftHand
                : isRightHand;
        }

        private static MetaAimHand GetStaticHand(InputDeviceCharacteristics handedness)
        {
            return handedness == InputDeviceCharacteristics.Left
                ? MetaAimHand.left
                : MetaAimHand.right;
        }

        private static MetaAimHand FindExistingHand(InputDeviceCharacteristics handedness)
        {
            MetaAimHand staticHand = GetStaticHand(handedness);
            if (staticHand != null)
            {
                if (staticHand.added)
                {
                    return staticHand;
                }

                SetStaticHand(handedness, null);
            }

            foreach (UnityEngine.InputSystem.InputDevice device in NewInputSystem.devices)
            {
                if (!(device is MetaAimHand metaAimHand) || !metaAimHand.added)
                {
                    continue;
                }

                foreach (UnityEngine.InputSystem.Utilities.InternedString usage in metaAimHand.usages)
                {
                    if (handedness == InputDeviceCharacteristics.Left &&
                        usage == UnityEngine.InputSystem.CommonUsages.LeftHand)
                    {
                        return metaAimHand;
                    }

                    if (handedness == InputDeviceCharacteristics.Right &&
                        usage == UnityEngine.InputSystem.CommonUsages.RightHand)
                    {
                        return metaAimHand;
                    }
                }
            }

            return null;
        }

        private static HandInteraction FindExistingInteraction(
            InputDeviceCharacteristics handedness)
        {
            foreach (UnityEngine.InputSystem.InputDevice device in NewInputSystem.devices)
            {
                if (device is HandInteraction interaction &&
                    interaction.added &&
                    HasHandedness(interaction, handedness))
                {
                    return interaction;
                }
            }

            return null;
        }

        private static void UpdateOwnedHand(
            MetaAimHand device,
            XRHand hand,
            XRCommonHandGestures commonGestures)
        {
            if (device == null || !device.added)
            {
                return;
            }

            if (!hand.isTracked)
            {
                device.UpdateHand(false, MetaAimFlags.None, Pose.identity, 0f, 0f, 0f, 0f);
                return;
            }

            float indexPinch = TryGetCommonPinch(commonGestures, out float commonPinch)
                ? commonPinch
                : CalculatePinch(hand, XRHandFingerID.Index);
            float middlePinch = CalculatePinch(hand, XRHandFingerID.Middle);
            float ringPinch = CalculatePinch(hand, XRHandFingerID.Ring);
            float littlePinch = CalculatePinch(hand, XRHandFingerID.Little);

            bool hasAimPose = TryGetAimPose(
                hand,
                commonGestures,
                out Pose aimPose,
                out bool hasPlatformAimPose);
            MetaAimFlags aimFlags = hasAimPose ? MetaAimFlags.Computed : MetaAimFlags.None;
            if (hasPlatformAimPose)
            {
                aimFlags |= MetaAimFlags.Valid;
            }

            AddPinchFlag(ref aimFlags, indexPinch, MetaAimFlags.IndexPinching);
            AddPinchFlag(ref aimFlags, middlePinch, MetaAimFlags.MiddlePinching);
            AddPinchFlag(ref aimFlags, ringPinch, MetaAimFlags.RingPinching);
            AddPinchFlag(ref aimFlags, littlePinch, MetaAimFlags.LittlePinching);

            device.UpdateHand(
                hasAimPose,
                aimFlags,
                aimPose,
                indexPinch,
                middlePinch,
                ringPinch,
                littlePinch);
        }

        private static bool TryGetCommonPinch(
            XRCommonHandGestures commonGestures,
            out float pinchStrength)
        {
            if (commonGestures != null && commonGestures.TryGetPinchValue(out pinchStrength))
            {
                pinchStrength = Mathf.Clamp01(pinchStrength);
                return true;
            }

            pinchStrength = 0f;
            return false;
        }

        private static void UpdateOwnedInteraction(
            PicoPreviewGraspHand device,
            XRHand hand,
            XRCommonHandGestures commonGestures,
            ref bool graspFirm)
        {
            if (device == null || !device.added)
            {
                graspFirm = false;
                return;
            }

            bool isTracked = hand.isTracked;
            float graspValue = 0f;
            if (isTracked && !TryGetCommonGrasp(commonGestures, out graspValue))
            {
                graspValue = CalculateGrasp(hand);
            }

            if (!isTracked || graspValue <= GraspFirmReleaseThreshold)
            {
                graspFirm = false;
            }
            else if (graspValue >= GraspFirmPressThreshold)
            {
                graspFirm = true;
            }

            PicoPreviewGraspState state = new PicoPreviewGraspState
            {
                graspValue = graspValue,
                graspFirm = graspFirm ? 1f : 0f,
                graspReady = isTracked ? 1f : 0f,
            };
            NewInputSystem.QueueStateEvent(device, state);
        }

        private static bool TryGetCommonGrasp(
            XRCommonHandGestures commonGestures,
            out float graspValue)
        {
            if (commonGestures != null && commonGestures.TryGetGraspValue(out graspValue))
            {
                graspValue = Mathf.Clamp01(graspValue);
                return true;
            }

            graspValue = 0f;
            return false;
        }

        private static float CalculateGrasp(XRHand hand)
        {
            float totalCurl = 0f;
            int validFingerCount = 0;
            foreach (XRHandFingerID finger in GraspFingers)
            {
                XRFingerShape shape = hand.CalculateFingerShape(
                    finger,
                    XRFingerShapeTypes.FullCurl);
                if (!shape.TryGetFullCurl(out float fullCurl))
                {
                    continue;
                }

                totalCurl += Mathf.Clamp01(fullCurl);
                validFingerCount++;
            }

            // 至少三根手指有完整数据才判定握拳，避免局部关节丢失造成误触发。
            return validFingerCount >= 3
                ? totalCurl / validFingerCount
                : 0f;
        }

        private static float CalculatePinch(XRHand hand, XRHandFingerID finger)
        {
            XRFingerShape shape = hand.CalculateFingerShape(finger, XRFingerShapeTypes.Pinch);
            return shape.TryGetPinch(out float pinchStrength)
                ? Mathf.Clamp01(pinchStrength)
                : 0f;
        }

        private static bool TryGetAimPose(
            XRHand hand,
            XRCommonHandGestures commonGestures,
            out Pose aimPose,
            out bool hasPlatformAimPose)
        {
            if (commonGestures != null && commonGestures.TryGetAimPose(out aimPose))
            {
                hasPlatformAimPose = true;
                return true;
            }

            Pose rootPose = hand.rootPose;
            Vector3 aimPosition = rootPose.position;
            if (hand.GetJoint(XRHandJointID.Palm).TryGetPose(out Pose palmPose))
            {
                aimPosition = palmPose.position;
            }
            else if (hand.GetJoint(XRHandJointID.Wrist).TryGetPose(out Pose wristPose))
            {
                aimPosition = wristPose.position;
            }

            // XRHand.rootPose 的前向轴沿手指方向，可作为缺少平台 Aim 扩展时的稳定近似。
            aimPose = new Pose(aimPosition, rootPose.rotation);
            hasPlatformAimPose = false;
            return true;
        }

        private static void AddPinchFlag(
            ref MetaAimFlags aimFlags,
            float pinchStrength,
            MetaAimFlags pinchFlag)
        {
            if (pinchStrength >= PinchFlagThreshold)
            {
                aimFlags |= pinchFlag;
            }
        }

        private static void SetStaticHand(
            InputDeviceCharacteristics handedness,
            MetaAimHand hand)
        {
            if (handedness == InputDeviceCharacteristics.Left)
            {
                MetaAimHand.left = hand;
            }
            else
            {
                MetaAimHand.right = hand;
            }
        }

        private static void StopSession()
        {
            sessionStarted = false;
            NewInputSystem.onDeviceChange -= OnInputDeviceChange;
            EditorApplication.update -= MaintainSession;
            DetachSubsystem();
            RemoveOwnedHands();
            RemoveOwnedInteractions();
            nextSubsystemPollTime = 0d;
            ResetNativeAimCache();
        }

        private static void OnDestroyingHandSubsystem(
            HandTracking.DestroyingSubsystemEventArgs eventArgs)
        {
            if (!ReferenceEquals(eventArgs.subsystem, activeSubsystem))
            {
                return;
            }

            DetachSubsystem();
            RemoveOwnedHands();
            RemoveOwnedInteractions();
        }

        private static void DetachSubsystem()
        {
            orderedAfterLeftHandDevice = null;
            orderedAfterRightHandDevice = null;
            if (activeSubsystem != null)
            {
                activeSubsystem.updatedHands -= OnUpdatedHands;
                activeSubsystem = null;
            }
        }

        private static void RemoveOwnedHands()
        {
            RemoveOwnedHand(ref ownedLeftHand, LeftOwnedDeviceSessionKey);
            RemoveOwnedHand(ref ownedRightHand, RightOwnedDeviceSessionKey);
        }

        private static void RemoveOwnedInteractions()
        {
            RemoveOwnedInteraction(
                ref ownedLeftInteraction,
                LeftOwnedInteractionSessionKey,
                ref leftGraspFirm);
            RemoveOwnedInteraction(
                ref ownedRightInteraction,
                RightOwnedInteractionSessionKey,
                ref rightGraspFirm);
        }

        private static void RemoveOwnedInteraction(
            ref PicoPreviewGraspHand ownedInteraction,
            string sessionKey,
            ref bool graspFirm)
        {
            graspFirm = false;
            if (ownedInteraction == null)
            {
                SessionState.EraseInt(sessionKey);
                return;
            }

            PicoPreviewGraspHand interaction = ownedInteraction;
            bool previousSuppression = suppressDeviceChangeNotifications;
            suppressDeviceChangeNotifications = true;
            try
            {
                if (interaction.added)
                {
                    NewInputSystem.RemoveDevice(interaction);
                }

                ownedInteraction = null;
                SessionState.EraseInt(sessionKey);
            }
            catch (Exception exception)
            {
                ownedInteraction = interaction;
                SessionState.SetInt(sessionKey, interaction.deviceId);
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Failed to remove a synthesized grasp input device; " +
                    "cleanup will retry on the next lifecycle transition: " +
                    exception.GetBaseException().Message);
            }
            finally
            {
                suppressDeviceChangeNotifications = previousSuppression;
            }
        }

        private static void RemoveOwnedHand(
            ref MetaAimHand ownedHand,
            string sessionKey)
        {
            if (ownedHand == null)
            {
                SessionState.EraseInt(sessionKey);
                return;
            }

            MetaAimHand hand = ownedHand;
            ClearStaticHandIfOwned(hand);
            bool previousSuppression = suppressDeviceChangeNotifications;
            suppressDeviceChangeNotifications = true;
            try
            {
                if (hand.added)
                {
                    NewInputSystem.RemoveDevice(hand);
                }

                ownedHand = null;
                SessionState.EraseInt(sessionKey);
            }
            catch (Exception exception)
            {
                // 保留引用与 SessionState，避免移除失败后继续创建并累积 stale 设备。
                ownedHand = hand;
                SessionState.SetInt(sessionKey, hand.deviceId);
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Failed to remove a synthesized pinch input device; " +
                    "cleanup will retry on the next lifecycle transition: " +
                    exception.GetBaseException().Message);
            }
            finally
            {
                suppressDeviceChangeNotifications = previousSuppression;
            }
        }

        private static void ClearStaticHandIfOwned(MetaAimHand hand)
        {
            if (ReferenceEquals(MetaAimHand.left, hand))
            {
                MetaAimHand.left = null;
            }

            if (ReferenceEquals(MetaAimHand.right, hand))
            {
                MetaAimHand.right = null;
            }
        }

        private static void RecoverOwnedHands()
        {
            ownedLeftHand = RecoverOwnedHand(
                LeftOwnedDeviceSessionKey,
                InputDeviceCharacteristics.Left);
            ownedRightHand = RecoverOwnedHand(
                RightOwnedDeviceSessionKey,
                InputDeviceCharacteristics.Right);
        }

        private static void RecoverOwnedInteractions()
        {
            ownedLeftInteraction = RecoverOwnedInteraction(
                LeftOwnedInteractionSessionKey,
                InputDeviceCharacteristics.Left,
                ref leftGraspFirm);
            ownedRightInteraction = RecoverOwnedInteraction(
                RightOwnedInteractionSessionKey,
                InputDeviceCharacteristics.Right,
                ref rightGraspFirm);
        }

        private static void RemoveLegacyOwnedInteractions()
        {
            RemoveLegacyOwnedInteraction(LeftOwnedInteractionSessionKey);
            RemoveLegacyOwnedInteraction(RightOwnedInteractionSessionKey);
        }

        private static void RemoveLegacyOwnedInteraction(string sessionKey)
        {
            int deviceId = SessionState.GetInt(sessionKey, -1);
            if (deviceId < 0)
            {
                return;
            }

            UnityEngine.InputSystem.InputDevice device = NewInputSystem.GetDeviceById(deviceId);
            if (device == null || device is PicoPreviewGraspHand)
            {
                return;
            }

            // 上一版使用 HandInteraction，热重载后必须先移除，避免它继续匹配 XRController 姿态绑定。
            if (!(device is HandInteraction))
            {
                SessionState.EraseInt(sessionKey);
                return;
            }

            bool previousSuppression = suppressDeviceChangeNotifications;
            suppressDeviceChangeNotifications = true;
            try
            {
                if (device.added)
                {
                    NewInputSystem.RemoveDevice(device);
                }

                SessionState.EraseInt(sessionKey);
            }
            catch (Exception exception)
            {
                Debug.LogWarning(
                    "[PICO OpenXR Preview] Failed to remove a legacy synthesized HandInteraction " +
                    "device; leave Play Mode once and retry: " +
                    exception.GetBaseException().Message);
            }
            finally
            {
                suppressDeviceChangeNotifications = previousSuppression;
            }
        }

        private static PicoPreviewGraspHand RecoverOwnedInteraction(
            string sessionKey,
            InputDeviceCharacteristics handedness,
            ref bool graspFirm)
        {
            graspFirm = false;
            int deviceId = SessionState.GetInt(sessionKey, -1);
            if (deviceId < 0)
            {
                return null;
            }

            PicoPreviewGraspHand interaction =
                NewInputSystem.GetDeviceById(deviceId) as PicoPreviewGraspHand;
            if (interaction == null || !interaction.added)
            {
                SessionState.EraseInt(sessionKey);
                return null;
            }

            if (!HasHandedness(interaction, handedness) ||
                HasNativeHandInteractionInput(handedness, interaction))
            {
                PicoPreviewGraspHand discardedInteraction = interaction;
                RemoveOwnedInteraction(
                    ref discardedInteraction,
                    sessionKey,
                    ref graspFirm);
                return null;
            }

            return interaction;
        }

        private static MetaAimHand RecoverOwnedHand(
            string sessionKey,
            InputDeviceCharacteristics handedness)
        {
            int deviceId = SessionState.GetInt(sessionKey, -1);
            if (deviceId < 0)
            {
                return null;
            }

            MetaAimHand hand = NewInputSystem.GetDeviceById(deviceId) as MetaAimHand;
            if (hand == null || !hand.added)
            {
                SessionState.EraseInt(sessionKey);
                return null;
            }

            if (!HasHandedness(hand, handedness) || HasNativeAimInput(handedness, hand))
            {
                // 原生设备可能先加入设备列表、后恢复 static，必须在覆盖 static 前完整退让。
                MetaAimHand discardedHand = hand;
                RemoveOwnedHand(ref discardedHand, sessionKey);
                return null;
            }

            MetaAimHand staticHand = GetStaticHand(handedness);
            if (staticHand != null && !staticHand.added)
            {
                SetStaticHand(handedness, null);
            }

            SetStaticHand(handedness, hand);
            return hand;
        }

        private static bool HasNativeHandInteractionInput(
            InputDeviceCharacteristics handedness,
            UnityEngine.InputSystem.InputDevice ignoredDevice = null)
        {
            ProbeNativeAimInputs(
                ignoredDevice,
                out _,
                out _,
                out bool hasNativeLeftInteraction,
                out bool hasNativeRightInteraction);
            return handedness == InputDeviceCharacteristics.Left
                ? hasNativeLeftInteraction
                : hasNativeRightInteraction;
        }

        private static void ResetCreationRetries()
        {
            leftCreationAttempts = 0;
            rightCreationAttempts = 0;
            leftInteractionCreationAttempts = 0;
            rightInteractionCreationAttempts = 0;
            leftCreationRetryTime = 0d;
            rightCreationRetryTime = 0d;
            leftInteractionCreationRetryTime = 0d;
            rightInteractionCreationRetryTime = 0d;
        }

        private static string GetOwnedDeviceSessionKey(InputDeviceCharacteristics handedness)
        {
            return handedness == InputDeviceCharacteristics.Left
                ? LeftOwnedDeviceSessionKey
                : RightOwnedDeviceSessionKey;
        }

        private static string GetOwnedInteractionSessionKey(
            InputDeviceCharacteristics handedness)
        {
            return handedness == InputDeviceCharacteristics.Left
                ? LeftOwnedInteractionSessionKey
                : RightOwnedInteractionSessionKey;
        }
    }
}

#endif
