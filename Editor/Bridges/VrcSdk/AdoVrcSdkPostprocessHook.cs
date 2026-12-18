using System;
using SHIKI.ADO.Editor;
using SHIKI.AvatarOptimization;
using UnityEditor;
using UnityEngine;
using VRC;
using VRC.SDKBase.Editor.BuildPipeline;
using VRC.SDKBase.Editor.Validation;

namespace SHIKI.ADO.Bridge.VrcSdk
{
    /// <summary>
    /// Reports a size-driven re-optimization plan after the VRCSDK has built the avatar bundle.
    /// It never rebuilds or mutates the avatar; the external build tool owns the rebuild loop.
    /// </summary>
    public sealed class AdoVrcSdkPostprocessHook : IVRCSDKPostprocessAvatarCallback
    {
        public int callbackOrder => 0;

        public void OnPostprocessAvatar()
        {
            var avatar = AdoVrcSdkPreprocessHook.LastAvatar;
            if (!avatar) return;

            string bundlePath = EditorPrefs.GetString("currentBuildingAssetBundlePath", "");
            if (string.IsNullOrEmpty(bundlePath)) return;

            bool mobile = ValidationEditorHelpers.IsMobilePlatform();
            bool downloadOver = ValidationEditorHelpers.CheckIfAssetBundleFileTooLarge(
                VRC.ContentType.Avatar, bundlePath, out int downloadSize, mobile);
            int downloadLimit = ValidationHelpers.GetAssetBundleSizeLimit(VRC.ContentType.Avatar, mobile);
            if (downloadOver)
                LogPlan(avatar, downloadSize, downloadLimit, "download", mobile);

            int uncompressedSize = 0;
            bool uncompressedOver = false;
            try
            {
                uncompressedOver = ValidationEditorHelpers.CheckIfUncompressedAssetBundleFileTooLarge(
                    VRC.ContentType.Avatar, out uncompressedSize, mobile);
            }
            catch (Exception error)
            {
                Debug.LogWarning("[ADO] Could not read the uncompressed avatar bundle size: " + error.Message);
            }
            if (uncompressedOver)
            {
                int uncompressedLimit =
                    ValidationHelpers.GetAssetBundleSizeLimit(ContentType.Avatar, mobile, false);
                LogPlan(avatar, uncompressedSize, uncompressedLimit, "uncompressed", mobile);
            }
        }

        private static void LogPlan(GameObject avatar, int measuredBytes, int limitBytes, string kind,
            bool mobile)
        {
            if (limitBytes <= 0 || measuredBytes <= limitBytes) return;
            var request = BuildRequestFromLastProfile();
            AdoSizeReoptimizationPlan plan;
            try
            {
                plan = AdoAndroidOptimizationApi.CreateSizeReoptimizationPlan(avatar, request,
                    measuredBytes, limitBytes, 2);
            }
            catch (Exception error)
            {
                Debug.LogWarning("[ADO] Could not create a size re-optimization plan: " + error.Message);
                return;
            }

            string message = "[ADO] Avatar " + kind + " bundle is over the VRChat size limit (" +
                             AdoSizeBudget.FormatBytes(measuredBytes) + " > " +
                             AdoSizeBudget.FormatBytes(limitBytes) + ", mobile=" + mobile + "). " +
                             plan.summary;
            if (plan.actions.Count > 0)
                message += " Plan: " + string.Join(" | ", plan.actions);
            if (!plan.canReoptimize)
                message += " No safe automatic step is available.";
            Debug.LogWarning(message);
        }

        private static AdoAndroidBudgetRequest BuildRequestFromLastProfile()
        {
            var request = AdoAndroidBudgetRequest.ForRank(AdoPerformanceRank.Medium);
            var profile = AdoVrcSdkPreprocessHook.LastProfile;
            if (profile?.materialMergeRules == null) return request;
            foreach (var rule in profile.materialMergeRules)
            {
                if (rule == null) continue;
                request.materialMergeRules.Add(new AdoMaterialMergeRequestRule
                {
                    materialGuid = rule.materialGuid ?? "",
                    materialPath = rule.materialPath ?? "",
                    materialName = rule.materialName ?? "",
                    policy = (MaterialMergePolicy)Mathf.Clamp(rule.policy, 0, 2),
                    groupId = rule.groupId ?? ""
                });
            }
            return request;
        }
    }
}
