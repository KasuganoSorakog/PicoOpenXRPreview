using System;
using System.Collections.Generic;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.XR;
using UnityEngine.Scripting;
using UnityEngine.XR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.Input;

#if USE_INPUT_SYSTEM_POSE_CONTROL
using PoseControl = UnityEngine.InputSystem.XR.PoseControl;
#else
using PoseControl = UnityEngine.XR.OpenXR.Input.PoseControl;
#endif

namespace SoraTools.PicoOpenXRPreview
{
    // 串流层只依赖 Unity OpenXR，避免 Android 端 PXR_Loader 切换 PICO SDK 的条件编译分支。
    public abstract class PicoStreamingControllerProfileBase : OpenXRInteractionFeature
    {
        public const string ExtensionString = "XR_BD_controller_interaction";

        protected abstract Type ControllerType { get; }
        protected abstract string DeviceLocalizedName { get; }
        protected abstract string ActionMapName { get; }
        protected abstract string InteractionProfile { get; }

        protected override void RegisterDeviceLayout()
        {
            // 具体设备类只负责区分产品；先注册基布局，确保其 InputControl 声明会被派生布局继承。
            UnityEngine.InputSystem.InputSystem.RegisterLayout<PicoStreamingController>();
            UnityEngine.InputSystem.InputSystem.RegisterLayout(
                ControllerType,
                matches: new InputDeviceMatcher()
                    .WithInterface(XRUtilities.InterfaceMatchAnyVersion)
                    .WithProduct(DeviceLocalizedName));
        }

        protected override void UnregisterDeviceLayout()
        {
            // 基布局没有设备匹配器，保留它可避免另一个仍启用的 PICO profile 失去布局依赖。
            UnityEngine.InputSystem.InputSystem.RemoveLayout(ControllerType.Name);
        }

        protected override void RegisterActionMapsWithRuntime()
        {
            string profile = InteractionProfile;
            AddActionMap(new ActionMapConfig
            {
                name = ActionMapName,
                localizedName = DeviceLocalizedName,
                desiredInteractionProfile = profile,
                manufacturer = "PICO",
                serialNumber = string.Empty,
                deviceInfos = new List<DeviceConfig>
                {
                    new DeviceConfig
                    {
                        characteristics = InputDeviceCharacteristics.HeldInHand |
                            InputDeviceCharacteristics.TrackedDevice |
                            InputDeviceCharacteristics.Controller |
                            InputDeviceCharacteristics.Left,
                        userPath = UserPaths.leftHand
                    },
                    new DeviceConfig
                    {
                        characteristics = InputDeviceCharacteristics.HeldInHand |
                            InputDeviceCharacteristics.TrackedDevice |
                            InputDeviceCharacteristics.Controller |
                            InputDeviceCharacteristics.Right,
                        userPath = UserPaths.rightHand
                    }
                },
                actions = new List<ActionConfig>
                {
                    CreateAction("grip", "Grip", ActionType.Axis1D, "Grip",
                        CreateBinding("/input/squeeze/value", profile)),
                    CreateAction("gripPressed", "Grip Pressed", ActionType.Binary, "GripButton",
                        CreateBinding("/input/squeeze/click", profile)),
                    CreateAction("primaryButton", "Primary Button", ActionType.Binary, "PrimaryButton",
                        CreateBinding("/input/x/click", profile, UserPaths.leftHand),
                        CreateBinding("/input/a/click", profile, UserPaths.rightHand)),
                    CreateAction("primaryTouched", "Primary Touched", ActionType.Binary, "PrimaryTouch",
                        CreateBinding("/input/x/touch", profile, UserPaths.leftHand),
                        CreateBinding("/input/a/touch", profile, UserPaths.rightHand)),
                    CreateAction("secondaryButton", "Secondary Button", ActionType.Binary, "SecondaryButton",
                        CreateBinding("/input/y/click", profile, UserPaths.leftHand),
                        CreateBinding("/input/b/click", profile, UserPaths.rightHand)),
                    CreateAction("secondaryTouched", "Secondary Touched", ActionType.Binary, "SecondaryTouch",
                        CreateBinding("/input/y/touch", profile, UserPaths.leftHand),
                        CreateBinding("/input/b/touch", profile, UserPaths.rightHand)),
                    CreateAction("menu", "Menu", ActionType.Binary, "Menu",
                        CreateBinding("/input/menu/click", profile, UserPaths.leftHand)),
                    CreateAction("system", "System", ActionType.Binary, "System",
                        CreateBinding("/input/system/click", profile)),
                    CreateAction("trigger", "Trigger", ActionType.Axis1D, "Trigger",
                        CreateBinding("/input/trigger/value", profile)),
                    CreateAction("triggerPressed", "Trigger Pressed", ActionType.Binary, "TriggerButton",
                        CreateBinding("/input/trigger/click", profile)),
                    CreateAction("triggerTouched", "Trigger Touched", ActionType.Binary, "TriggerTouch",
                        CreateBinding("/input/trigger/touch", profile)),
                    CreateAction("thumbstick", "Thumbstick", ActionType.Axis2D, "Primary2DAxis",
                        CreateBinding("/input/thumbstick", profile)),
                    CreateAction("thumbstickClicked", "Thumbstick Clicked", ActionType.Binary,
                        "Primary2DAxisClick", CreateBinding("/input/thumbstick/click", profile)),
                    CreateAction("thumbstickTouched", "Thumbstick Touched", ActionType.Binary,
                        "Primary2DAxisTouch", CreateBinding("/input/thumbstick/touch", profile)),
                    CreateAction("devicePose", "Device Pose", ActionType.Pose, "Device",
                        CreateBinding("/input/grip/pose", profile)),
                    CreateAction("pointer", "Pointer Pose", ActionType.Pose, "Pointer",
                        CreateBinding("/input/aim/pose", profile)),
                    CreateAction("batteryLevel", "Battery Level", ActionType.Axis1D, "BatteryLevel",
                        CreateBinding("/input/battery/value", profile)),
                    CreateAction("haptic", "Haptic Output", ActionType.Vibrate, "Haptic",
                        CreateBinding("/output/haptic", profile))
                }
            });
        }

        protected override InteractionProfileType GetInteractionProfileType()
        {
            return InteractionProfileType.XRController;
        }

        protected override string GetDeviceLayoutName()
        {
            return ControllerType.Name;
        }

        private static ActionConfig CreateAction(
            string name,
            string localizedName,
            ActionType type,
            string usage,
            params ActionBinding[] bindings)
        {
            return new ActionConfig
            {
                name = name,
                localizedName = localizedName,
                type = type,
                usages = new List<string> { usage },
                bindings = new List<ActionBinding>(bindings)
            };
        }

        private static ActionBinding CreateBinding(
            string interactionPath,
            string interactionProfile,
            string userPath = null)
        {
            var binding = new ActionBinding
            {
                interactionPath = interactionPath,
                interactionProfileName = interactionProfile
            };
            if (!string.IsNullOrEmpty(userPath))
            {
                binding.userPaths = new List<string> { userPath };
            }

            return binding;
        }
    }

    [Preserve]
    [InputControlLayout(
        displayName = "PICO Streaming Controller (OpenXR)",
        commonUsages = new[] { "LeftHand", "RightHand" })]
    public class PicoStreamingController : XRControllerWithRumble
    {
        [Preserve, InputControl(aliases = new[] { "Primary2DAxis", "Joystick" }, usage = "Primary2DAxis")]
        public Vector2Control thumbstick { get; private set; }

        [Preserve, InputControl(aliases = new[] { "GripAxis", "squeeze" }, usage = "Grip")]
        public AxisControl grip { get; private set; }

        [Preserve, InputControl(aliases = new[] { "GripButton", "squeezeClicked" }, usage = "GripButton")]
        public ButtonControl gripPressed { get; private set; }

        [Preserve, InputControl(aliases = new[] { "Primary", "menuButton" }, usage = "Menu")]
        public ButtonControl menu { get; private set; }

        [Preserve, InputControl(alias = "systemButton", usage = "System")]
        public ButtonControl system { get; private set; }

        [Preserve, InputControl(aliases = new[] { "A", "X", "buttonA", "buttonX" }, usage = "PrimaryButton")]
        public ButtonControl primaryButton { get; private set; }

        [Preserve, InputControl(
            aliases = new[] { "ATouched", "XTouched", "ATouch", "XTouch" },
            usage = "PrimaryTouch")]
        public ButtonControl primaryTouched { get; private set; }

        [Preserve, InputControl(aliases = new[] { "B", "Y", "buttonB", "buttonY" }, usage = "SecondaryButton")]
        public ButtonControl secondaryButton { get; private set; }

        [Preserve, InputControl(
            aliases = new[] { "BTouched", "YTouched", "BTouch", "YTouch" },
            usage = "SecondaryTouch")]
        public ButtonControl secondaryTouched { get; private set; }

        [Preserve, InputControl(usage = "Trigger")]
        public AxisControl trigger { get; private set; }

        [Preserve, InputControl(aliases = new[] { "indexButton", "triggerbutton" }, usage = "TriggerButton")]
        public ButtonControl triggerPressed { get; private set; }

        [Preserve, InputControl(aliases = new[] { "indexTouch", "indexNearTouched" }, usage = "TriggerTouch")]
        public ButtonControl triggerTouched { get; private set; }

        [Preserve, InputControl(
            aliases = new[] { "JoystickOrPadPressed", "thumbstickClick", "joystickClicked" },
            usage = "Primary2DAxisClick")]
        public ButtonControl thumbstickClicked { get; private set; }

        [Preserve, InputControl(
            aliases = new[] { "JoystickOrPadTouched", "thumbstickTouch", "joystickTouched" },
            usage = "Primary2DAxisTouch")]
        public ButtonControl thumbstickTouched { get; private set; }

        [Preserve, InputControl(offset = 0, aliases = new[] { "device", "gripPose" }, usage = "Device")]
        public PoseControl devicePose { get; private set; }

        [Preserve, InputControl(offset = 0, alias = "aimPose", usage = "Pointer")]
        public PoseControl pointer { get; private set; }

        [Preserve, InputControl(offset = 28, usage = "IsTracked")]
        public new ButtonControl isTracked { get; private set; }

        [Preserve, InputControl(offset = 32, usage = "TrackingState")]
        public new IntegerControl trackingState { get; private set; }

        [Preserve, InputControl(offset = 36, noisy = true, alias = "gripPosition")]
        public new Vector3Control devicePosition { get; private set; }

        [Preserve, InputControl(offset = 48, noisy = true, alias = "gripOrientation")]
        public new QuaternionControl deviceRotation { get; private set; }

        [Preserve, InputControl(offset = 96)]
        public Vector3Control pointerPosition { get; private set; }

        [Preserve, InputControl(offset = 108, alias = "pointerOrientation")]
        public QuaternionControl pointerRotation { get; private set; }

        [Preserve, InputControl(usage = "Haptic")]
        public HapticControl haptic { get; private set; }

        [Preserve, InputControl(usage = "BatteryLevel")]
        public AxisControl batteryLevel { get; private set; }

        protected override void FinishSetup()
        {
            base.FinishSetup();
            thumbstick = GetChildControl<Vector2Control>("thumbstick");
            grip = GetChildControl<AxisControl>("grip");
            gripPressed = GetChildControl<ButtonControl>("gripPressed");
            menu = GetChildControl<ButtonControl>("menu");
            system = GetChildControl<ButtonControl>("system");
            primaryButton = GetChildControl<ButtonControl>("primaryButton");
            primaryTouched = GetChildControl<ButtonControl>("primaryTouched");
            secondaryButton = GetChildControl<ButtonControl>("secondaryButton");
            secondaryTouched = GetChildControl<ButtonControl>("secondaryTouched");
            trigger = GetChildControl<AxisControl>("trigger");
            triggerPressed = GetChildControl<ButtonControl>("triggerPressed");
            triggerTouched = GetChildControl<ButtonControl>("triggerTouched");
            thumbstickClicked = GetChildControl<ButtonControl>("thumbstickClicked");
            thumbstickTouched = GetChildControl<ButtonControl>("thumbstickTouched");
            devicePose = GetChildControl<PoseControl>("devicePose");
            pointer = GetChildControl<PoseControl>("pointer");
            isTracked = GetChildControl<ButtonControl>("isTracked");
            trackingState = GetChildControl<IntegerControl>("trackingState");
            devicePosition = GetChildControl<Vector3Control>("devicePosition");
            deviceRotation = GetChildControl<QuaternionControl>("deviceRotation");
            pointerPosition = GetChildControl<Vector3Control>("pointerPosition");
            pointerRotation = GetChildControl<QuaternionControl>("pointerRotation");
            haptic = GetChildControl<HapticControl>("haptic");
            batteryLevel = GetChildControl<AxisControl>("batteryLevel");
        }
    }

    [Preserve]
    [InputControlLayout(
        displayName = "PICO 4 Streaming Controller (OpenXR)",
        commonUsages = new[] { "LeftHand", "RightHand" })]
    public sealed class Pico4StreamingController : PicoStreamingController
    {
    }

    [Preserve]
    [InputControlLayout(
        displayName = "PICO 4 Ultra Streaming Controller (OpenXR)",
        commonUsages = new[] { "LeftHand", "RightHand" })]
    public sealed class Pico4UltraStreamingController : PicoStreamingController
    {
    }
}
