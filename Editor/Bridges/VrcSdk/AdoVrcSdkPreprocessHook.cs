using SHIKI.ADO.Editor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace SHIKI.ADO.Bridge.VrcSdk
{
    public sealed class AdoVrcSdkPreprocessHook : IVRCSDKPreprocessAvatarCallback
    {
        public int callbackOrder => -1025;

        public bool OnPreprocessAvatar(GameObject avatarGameObject)
        {
            if (!avatarGameObject) return true;
            var component = AdoRunner.FindOptimizerComponent(avatarGameObject);
            if (AdoExecutionGuard.ShouldSkipVrcSdk(avatarGameObject))
            {
                AdoRunner.StripAdoComponents(avatarGameObject);
                return true;
            }

            if (component && component.enabledOptimization && component.applyOnVrcSdkBuild)
            {
                AdoRunner.RunInPlace(avatarGameObject, component.profile, AdoExecutionSource.VrcSdk);
            }
            else
            {
                AdoRunner.StripAdoComponents(avatarGameObject);
            }
            return true;
        }
    }
}
