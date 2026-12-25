using UnityEditor;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features;
using UnityEngine.XR.OpenXR.Features.Interactions;
using UnityEngine.XR.Hands.OpenXR;
using System.Linq;
using System.Collections.Generic;

namespace SoraTools.PicoOpenXRPreview.Editor
{
    internal static class PicoOpenXRPreviewConfigurator
    {

        private const string LivePreviewLoaderType = "Unity.XR.PICO.LivePreview.PXR_PTLoader";

        internal static void ApplyRecommendedConfiguration()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError("[PICO OpenXR Preview] Configuration cannot change during Play Mode.");
                return;
            }

            XRGeneralSettingsPerBuildTarget perBuildTargetSettings = ResolveProjectXrSettings();
            var generalSettings = perBuildTargetSettings?.SettingsForBuildTarget(BuildTargetGroup.Standalone);
            if (generalSettings == null || generalSettings.Manager == null)
            {
                Debug.LogError("[PICO OpenXR Preview] Standalone XR General Settings are missing.");
                return;
            }

            var manager = generalSettings.Manager;
            XRPackageMetadataStore.RemoveLoader(
                manager,
                LivePreviewLoaderType,
                BuildTargetGroup.Standalone);

            bool hasOpenXRLoader = manager.activeLoaders.Any(loader => loader is OpenXRLoader);
            if (!hasOpenXRLoader && !XRPackageMetadataStore.AssignLoader(
                    manager,
                    typeof(OpenXRLoader).FullName,
                    BuildTargetGroup.Standalone))
            {
                Debug.LogError("[PICO OpenXR Preview] Failed to assign OpenXRLoader to Standalone.");
                return;
            }

            generalSettings.InitManagerOnStart = true;

            OpenXRSettings existingSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(
                BuildTargetGroup.Standalone);
            RemoveFeatureWithMissingScript(existingSettings, Pico4StreamingControllerProfile.FeatureId);
            RemoveFeatureWithMissingScript(existingSettings, Pico4UltraStreamingControllerProfile.FeatureId);
            FeatureHelpers.RefreshFeatures(BuildTargetGroup.Standalone);
            var openXRSettings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            if (openXRSettings == null)
            {
                Debug.LogError("[PICO OpenXR Preview] Standalone OpenXR Settings are missing.");
                return;
            }

            EnableFeature(openXRSettings, Pico4StreamingControllerProfile.FeatureId);
            EnableFeature(openXRSettings, Pico4UltraStreamingControllerProfile.FeatureId);
            EnableFeature(openXRSettings, OculusTouchControllerProfile.featureId);
            EnableFeature(openXRSettings, KHRSimpleControllerProfile.featureId);
            SetFeatureEnabled<HandTracking>(openXRSettings, true);
            SetFeatureEnabled<MicrosoftHandInteraction>(openXRSettings, false);
            SetFeatureEnabled(openXRSettings, PicoOpenXRPreviewSettings.UnityMockRuntimeFeatureId, false);
            SetFeatureEnabled(openXRSettings, PicoOpenXRPreviewSettings.UnityMockInteractionFeatureId, false);
            SetFeatureEnabled(openXRSettings, PicoOpenXRPreviewSettings.ViveMockRuntimeFeatureId, false);
            openXRSettings.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;

            EditorUtility.SetDirty(generalSettings);
            EditorUtility.SetDirty(manager);
            EditorUtility.SetDirty(openXRSettings);
            AssetDatabase.SaveAssets();

            Debug.Log(
                "[PICO OpenXR Preview] Standalone is configured for OpenXR with native PICO 4/4 Ultra " +
                "controller profiles, Oculus/KHR fallbacks and the XR Hands subsystem. " +
                "Live Preview and Mock Runtime features remain installed but inactive.");
        }

        private static XRGeneralSettingsPerBuildTarget ResolveProjectXrSettings()
        {
            EditorBuildSettings.TryGetConfigObject(
                XRGeneralSettings.k_SettingsKey,
                out XRGeneralSettingsPerBuildTarget registeredSettings);
            string registeredPath = AssetDatabase.GetAssetPath(registeredSettings);
            if (IsUsableProjectSettings(registeredSettings, registeredPath))
            {
                return registeredSettings;
            }

            var candidates = new List<(XRGeneralSettingsPerBuildTarget Settings, string Path)>();
            foreach (string guid in AssetDatabase.FindAssets("t:XRGeneralSettingsPerBuildTarget"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var settings = AssetDatabase.LoadAssetAtPath<XRGeneralSettingsPerBuildTarget>(path);
                if (IsUsableProjectSettings(settings, path))
                {
                    candidates.Add((settings, path));
                }
            }

            (XRGeneralSettingsPerBuildTarget Settings, string Path) selected = candidates
                .OrderByDescending(candidate => GetProjectSettingsScore(candidate.Path))
                .FirstOrDefault();
            if (selected.Settings == null)
            {
                return registeredSettings;
            }

            EditorBuildSettings.AddConfigObject(
                XRGeneralSettings.k_SettingsKey,
                selected.Settings,
                true);
            Debug.LogWarning(
                $"[PICO OpenXR Preview] Repaired the XR Management settings registration. " +
                $"Previous asset: '{registeredPath ?? "none"}', project asset: '{selected.Path}'.");
            return selected.Settings;
        }

        private static bool IsUsableProjectSettings(
            XRGeneralSettingsPerBuildTarget settings,
            string assetPath)
        {
            if (settings == null ||
                string.IsNullOrWhiteSpace(assetPath) ||
                IsTemporaryTestAsset(assetPath))
            {
                return false;
            }

            return settings.HasManagerSettingsForBuildTarget(BuildTargetGroup.Standalone);
        }

        private static bool IsTemporaryTestAsset(string assetPath)
        {
            string normalizedPath = assetPath.Replace('\\', '/');
            return normalizedPath.IndexOf("/Temp/", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalizedPath.IndexOf("/Test/", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                normalizedPath.IndexOf("/Tests/", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                System.IO.Path.GetFileName(normalizedPath).StartsWith(
                    "Test_",
                    System.StringComparison.OrdinalIgnoreCase);
        }

        private static int GetProjectSettingsScore(string assetPath)
        {
            string normalizedPath = assetPath.Replace('\\', '/');
            int score = normalizedPath.StartsWith("Assets/XR/", System.StringComparison.OrdinalIgnoreCase)
                ? 100
                : 0;
            if (string.Equals(
                    System.IO.Path.GetFileName(normalizedPath),
                    "XRGeneralSettingsPerBuildTarget.asset",
                    System.StringComparison.OrdinalIgnoreCase))
            {
                score += 10;
            }

            return score;
        }

        private static void RemoveFeatureWithMissingScript(OpenXRSettings settings, string featureId)
        {
            if (settings == null)
            {
                return;
            }

            OpenXRFeature feature = FeatureHelpers.GetFeatureWithIdForBuildTarget(
                BuildTargetGroup.Standalone,
                featureId);
            if (feature == null)
            {
                return;
            }

            var featureObject = new SerializedObject(feature);
            SerializedProperty scriptProperty = featureObject.FindProperty("m_Script");
            if (scriptProperty != null && scriptProperty.objectReferenceValue != null)
            {
                return;
            }

            var settingsObject = new SerializedObject(settings);
            SerializedProperty featuresProperty = settingsObject.FindProperty("features");
            if (featuresProperty == null || !featuresProperty.isArray)
            {
                throw new System.InvalidOperationException("OpenXR Settings feature array was not found.");
            }

            for (int index = featuresProperty.arraySize - 1; index >= 0; index--)
            {
                SerializedProperty element = featuresProperty.GetArrayElementAtIndex(index);
                if (element.objectReferenceValue != feature)
                {
                    continue;
                }

                featuresProperty.DeleteArrayElementAtIndex(index);
                if (index < featuresProperty.arraySize &&
                    featuresProperty.GetArrayElementAtIndex(index).objectReferenceValue == null)
                {
                    featuresProperty.DeleteArrayElementAtIndex(index);
                }
            }

            settingsObject.ApplyModifiedPropertiesWithoutUndo();
            Object.DestroyImmediate(feature, true);
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
        }

        private static void EnableFeature(OpenXRSettings settings, string featureId)
        {
            OpenXRFeature feature = FeatureHelpers.GetFeatureWithIdForBuildTarget(
                BuildTargetGroup.Standalone,
                featureId);
            if (feature == null)
            {
                throw new System.InvalidOperationException(
                    $"OpenXR feature was not discovered for Standalone: {featureId}");
            }

            feature.enabled = true;
            EditorUtility.SetDirty(feature);
        }

        private static void SetFeatureEnabled<TFeature>(OpenXRSettings settings, bool enabled)
            where TFeature : OpenXRFeature
        {
            TFeature feature = settings.GetFeature<TFeature>();
            if (feature == null)
            {
                throw new System.InvalidOperationException(
                    $"OpenXR feature was not discovered for Standalone: {typeof(TFeature).FullName}");
            }

            feature.enabled = enabled;
            EditorUtility.SetDirty(feature);
        }

        private static void SetFeatureEnabled(OpenXRSettings settings, string featureId, bool enabled)
        {
            OpenXRFeature feature = FeatureHelpers.GetFeatureWithIdForBuildTarget(
                BuildTargetGroup.Standalone,
                featureId);
            if (feature == null)
            {
                return;
            }

            feature.enabled = enabled;
            EditorUtility.SetDirty(feature);
        }
    }
}
