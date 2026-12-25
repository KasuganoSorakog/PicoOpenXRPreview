using System;

#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.XR.OpenXR.Features;
#endif

namespace SoraTools.PicoOpenXRPreview
{
#if UNITY_EDITOR
    [OpenXRFeature(
        UiName = "PICO 4 Ultra Streaming Controller Profile",
        Desc = "Enables the native PICO 4 Ultra interaction profile for Windows editor streaming.",
        Company = "SoraTools",
        Version = "1.0.0",
        BuildTargetGroups = new[] { BuildTargetGroup.Standalone },
        OpenxrExtensionStrings = PicoStreamingControllerProfileBase.ExtensionString,
        Category = FeatureCategory.Interaction,
        FeatureId = FeatureId)]
#endif
    public sealed class Pico4UltraStreamingControllerProfile : PicoStreamingControllerProfileBase
    {
        public const string FeatureId = "com.soratools.openxr.feature.input.pico4ultra.streaming";

        protected override Type ControllerType => typeof(Pico4UltraStreamingController);
        protected override string DeviceLocalizedName => "PICO4 Ultra Touch Controller OpenXR";
        protected override string ActionMapName => "PICO4UltraStreamingController";
        protected override string InteractionProfile => "/interaction_profiles/bytedance/pico4s_controller";
    }
}
