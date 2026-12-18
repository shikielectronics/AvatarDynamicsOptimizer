using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using SHIKI.AvatarOptimization.Safety;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace SHIKI.ADO.Editor
{
    [Serializable]
    public sealed class AdoSizeReoptimizationPlan
    {
        public long estimatedBefore;
        public long targetEstimatedBytes;
        public long requiredReductionBytes;
        public double requiredRatio;
        public bool canReoptimize;
        public string summary = "";
        public readonly List<string> actions = new List<string>();
    }

    public sealed class AdoSizeReoptimizationResult
    {
        public bool changed;
        public long estimatedBefore;
        public long estimatedAfter;
        public long targetEstimatedBytes;
        public readonly List<string> actions = new List<string>();
        public string stopReason = "";
    }

    /// <summary>
    /// Size-driven re-optimization applied to an avatar that is already a Copy-on-Write clone.
    /// Every changed material, texture and mesh is cloned before it is touched, so the source
    /// avatar and its assets stay unchanged.
    /// </summary>
    public static class AdoSizeReoptimizer
    {
        private const string GeneratedFolder = "Assets/ADO_Generated/SizeReoptimize";
        private const int MaxCompressionCopiesPerCall = 8;

        public static AdoSizeReoptimizationResult Reoptimize(GameObject avatarRoot,
            AdoAndroidBudgetRequest request, long measuredBytes, long limitBytes, int attempt,
            CancellationToken cancellationToken = default)
        {
            if (!avatarRoot) throw new ArgumentNullException(nameof(avatarRoot));
            request ??= AdoAndroidBudgetRequest.ForRank(AdoPerformanceRank.Medium);
            attempt = Math.Max(0, attempt);
            cancellationToken.ThrowIfCancellationRequested();

            var result = new AdoSizeReoptimizationResult();
            var before = AdoSizeBudget.Estimate(avatarRoot);
            result.estimatedBefore = before.totalBytes;
            result.estimatedAfter = before.totalBytes;

            if (limitBytes <= 0 || measuredBytes <= limitBytes)
            {
                result.stopReason = "WithinSizeLimit";
                return result;
            }
            if (before.totalBytes <= 0)
            {
                result.stopReason = "NoMeasurableContent";
                return result;
            }

            double requiredRatio = limitBytes / (double)measuredBytes;
            long target = Math.Max(1L, (long)Math.Ceiling(before.totalBytes * requiredRatio));
            target = Math.Min(target, before.totalBytes);
            result.targetEstimatedBytes = target;

            var context = new ReoptimizationContext();
            bool changed = false;

            changed |= ResizeTextures(avatarRoot, target, attempt, context, result.actions,
                cancellationToken);
            var after = AdoSizeBudget.Estimate(avatarRoot);
            if (after.totalBytes <= target)
            {
                Finish(result, before, after, true, changed, "EstimatedSizeWithinTarget");
                return result;
            }

            if (attempt >= 1)
            {
                changed |= ReduceMipmaps(avatarRoot, target, context, result.actions,
                    cancellationToken, out _);
                after = AdoSizeBudget.Estimate(avatarRoot);
                if (after.totalBytes <= target)
                {
                    Finish(result, before, after, true, changed, "EstimatedSizeWithinTarget");
                    return result;
                }

                changed |= IncreaseAndroidCompression(avatarRoot, target, attempt, context,
                    result.actions, cancellationToken);
                after = AdoSizeBudget.Estimate(avatarRoot);
                if (after.totalBytes <= target)
                {
                    Finish(result, before, after, true, changed, "EstimatedSizeWithinTarget");
                    return result;
                }

                changed |= RemoveUnusedBlendShapes(avatarRoot, context, result.actions,
                    cancellationToken, out _);
                after = AdoSizeBudget.Estimate(avatarRoot);
                if (after.totalBytes <= target)
                {
                    Finish(result, before, after, true, changed, "EstimatedSizeWithinTarget");
                    return result;
                }
            }

            if (attempt >= 2)
            {
                changed |= DecimateMeshes(avatarRoot, target, request, context, result.actions,
                    cancellationToken, out _);
                after = AdoSizeBudget.Estimate(avatarRoot);
            }

            string stopReason;
            if (!changed)
                stopReason = attempt <= 0
                    ? "NoSafeReductionAtAttempt0; retry with attempt 1 for compression and BlendShape cleanup"
                    : attempt == 1
                        ? "NoSafeReductionAtAttempt1; retry with attempt 2 for mesh decimation"
                        : "NoSafeReductionAvailable";
            else if (after.totalBytes > target && attempt <= 0)
                stopReason = "TextureResizeExhausted; retry with attempt 1 for compression and BlendShape cleanup";
            else if (after.totalBytes > target && attempt == 1)
                stopReason = "SafeTextureAndBlendShapeStepsExhausted; retry with attempt 2 for mesh decimation";
            else if (after.totalBytes > target)
                stopReason = "SafeReductionStepsExhausted";
            else
                stopReason = "EstimatedSizeWithinTarget";
            Finish(result, before, after, false, changed, stopReason);
            return result;
        }

        public static AdoSizeReoptimizationPlan CreatePlan(GameObject avatarRoot,
            AdoAndroidBudgetRequest request, long measuredBytes, long limitBytes, int attempt,
            CancellationToken cancellationToken = default)
        {
            if (!avatarRoot) throw new ArgumentNullException(nameof(avatarRoot));
            attempt = Math.Max(0, attempt);
            var plan = new AdoSizeReoptimizationPlan();
            var estimate = AdoSizeBudget.Estimate(avatarRoot);
            plan.estimatedBefore = estimate.totalBytes;
            if (limitBytes <= 0 || measuredBytes <= limitBytes || estimate.totalBytes <= 0)
            {
                plan.summary = "The measured bundle is already within the VRChat size limit.";
                return plan;
            }

            double ratio = limitBytes / (double)measuredBytes;
            plan.requiredRatio = Math.Max(0d, Math.Min(1d, ratio));
            plan.targetEstimatedBytes = Math.Max(1L,
                (long)Math.Ceiling(estimate.totalBytes * ratio));
            plan.requiredReductionBytes =
                Math.Max(0L, estimate.totalBytes - plan.targetEstimatedBytes);
            plan.canReoptimize = true;

            if (estimate.textureBytes > 0)
                plan.actions.Add(
                    "Halve the max size of the largest textures (aspect preserved; normal maps keep a higher floor).");
            if (attempt >= 1)
            {
                plan.actions.Add("Drop mipmaps on non-normal textures and raise Android ASTC block sizes / crunch where the importer supports it.");
                plan.actions.Add("Remove unused, constant and duplicate BlendShapes with the existing copy-on-write pass.");
            }
            if (attempt >= 2)
                plan.actions.Add("Decimate meshes with the existing pose-safe decimation pass as the final step.");
            if (plan.actions.Count == 0)
            {
                plan.canReoptimize = false;
                plan.summary = "No safe size-reduction step is available for this hierarchy.";
            }
            else
            {
                plan.summary = "Need to reduce about " + AdoSizeBudget.FormatBytes(plan.requiredReductionBytes) +
                               " (" + (plan.requiredRatio * 100d).ToString("0.0") + "% of the measured bundle).";
            }
            cancellationToken.ThrowIfCancellationRequested();
            return plan;
        }

        private sealed class ReoptimizationContext
        {
            public readonly AssetCloneRegistry Clones = new AssetCloneRegistry();
            public readonly Dictionary<Material, Material> MaterialClones = new Dictionary<Material, Material>();
        }

        private sealed class TextureEntry
        {
            public Texture2D Texture;
            public bool Normal;
            public int Width;
            public int Height;
            public int OriginalWidth;
            public int OriginalHeight;
            public long Bytes;
            public bool Changed;
        }

        private static bool ResizeTextures(GameObject root, long target, int attempt,
            ReoptimizationContext context, List<string> actions, CancellationToken token)
        {
            var estimate = AdoSizeBudget.Estimate(root);
            long targetTextureBytes = target - estimate.NonTextureBytes;
            if (estimate.textureBytes <= 0 || targetTextureBytes <= 0) return false;

            var entries = CollectTextures(root);
            if (entries.Count == 0) return false;
            long planned = 0;
            foreach (var entry in entries)
            {
                entry.Width = entry.Texture.width;
                entry.Height = entry.Texture.height;
                entry.OriginalWidth = entry.Width;
                entry.OriginalHeight = entry.Height;
                entry.Bytes = AdoSizeBudget.EstimateTextureBytes(entry.Texture, entry.Width, entry.Height);
                planned += entry.Bytes;
            }

            int colorFloor = attempt <= 0 ? 64 : attempt == 1 ? 32 : 16;
            int normalFloor = attempt <= 0 ? 256 : attempt == 1 ? 128 : 64;
            for (int iteration = 0; iteration < 256 && planned > targetTextureBytes; iteration++)
            {
                token.ThrowIfCancellationRequested();
                TextureEntry largest = null;
                int largestArea = 0;
                foreach (var entry in entries)
                {
                    int floor = entry.Normal ? normalFloor : colorFloor;
                    if (entry.Width <= floor && entry.Height <= floor) continue;
                    int area = entry.Width * entry.Height;
                    if (area <= largestArea) continue;
                    largestArea = area;
                    largest = entry;
                }
                if (largest == null) break;

                int floorSize = largest.Normal ? normalFloor : colorFloor;
                int largestSide = Math.Max(largest.Width, largest.Height);
                int newLargestSide = Math.Max(floorSize, largestSide / 2);
                if (newLargestSide >= largestSide) break;
                float scale = newLargestSide / (float)largestSide;
                int newWidth = Math.Max(1, Mathf.RoundToInt(largest.Width * scale));
                int newHeight = Math.Max(1, Mathf.RoundToInt(largest.Height * scale));
                if (newWidth >= largest.Width && newHeight >= largest.Height) break;

                planned -= largest.Bytes;
                largest.Width = newWidth;
                largest.Height = newHeight;
                largest.Bytes = AdoSizeBudget.EstimateTextureBytes(largest.Texture, newWidth, newHeight);
                largest.Changed = true;
                planned += largest.Bytes;
            }

            bool changed = false;
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                if (!entry.Changed) continue;
                var replacement = CreateResizedTextureCopy(entry.Texture, entry.Width, entry.Height, context);
                if (!replacement) continue;
                ApplyTextureReplacement(root, entry.Texture, replacement, context);
                actions.Add("texture-resize:" + entry.Texture.name + ":" + entry.OriginalWidth + "x" +
                            entry.OriginalHeight + "->" + entry.Width + "x" + entry.Height);
                changed = true;
            }
            return changed;
        }

        private static List<TextureEntry> CollectTextures(GameObject root)
        {
            var entries = new Dictionary<Texture2D, TextureEntry>();
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer) continue;
                foreach (var material in renderer.sharedMaterials)
                {
                    if (!material) continue;
                    foreach (string property in material.GetTexturePropertyNames())
                    {
                        if (!(material.GetTexture(property) is Texture2D texture) || !texture) continue;
                        if (!entries.TryGetValue(texture, out var entry))
                        {
                            entry = new TextureEntry { Texture = texture };
                            entries[texture] = entry;
                        }
                        if (IsNormalProperty(property)) entry.Normal = true;
                    }
                }
            }
            var list = new List<TextureEntry>(entries.Values);
            list.Sort((left, right) =>
            {
                int byArea = (right.Texture.width * right.Texture.height)
                    .CompareTo(left.Texture.width * left.Texture.height);
                if (byArea != 0) return byArea;
                return string.Compare(left.Texture.name, right.Texture.name, StringComparison.Ordinal);
            });
            return list;
        }

        private static bool ReduceMipmaps(GameObject root, long target, ReoptimizationContext context,
            List<string> actions, CancellationToken token, out int reduced)
        {
            reduced = 0;
            bool changed = false;
            foreach (var entry in CollectTextures(root))
            {
                token.ThrowIfCancellationRequested();
                if (entry.Normal) continue;
                if (entry.Texture.mipmapCount <= 1) continue;
                var estimate = AdoSizeBudget.Estimate(root);
                if (estimate.totalBytes <= target) break;
                Texture2D replacement = null;
                string path = AssetDatabase.GetAssetPath(entry.Texture);
                if (!string.IsNullOrEmpty(path) &&
                    AssetImporter.GetAtPath(path) is TextureImporter importer)
                {
                    var android = importer.GetPlatformTextureSettings("Android");
                    replacement = CreateAssetTextureCopy(entry.Texture, entry.Texture.width,
                        entry.Texture.height, EffectiveAndroidFormat(importer, android),
                        android.crunchedCompression, context, false, out _);
                }
                if (!replacement)
                {
                    replacement = CopyTexture(entry.Texture, entry.Texture.width, entry.Texture.height,
                        mipmaps: false);
                }
                if (!replacement) continue;
                ApplyTextureReplacement(root, entry.Texture, replacement, context);
                actions.Add("mipmaps-off:" + entry.Texture.name);
                reduced++;
                changed = true;
            }
            return changed;
        }

        private static bool IncreaseAndroidCompression(GameObject root, long target, int attempt,
            ReoptimizationContext context, List<string> actions, CancellationToken token)
        {
            bool changed = false;
            int copies = 0;
            foreach (var entry in CollectTextures(root))
            {
                token.ThrowIfCancellationRequested();
                if (copies >= MaxCompressionCopiesPerCall) break;
                var estimate = AdoSizeBudget.Estimate(root);
                if (estimate.totalBytes <= target) break;
                string path = AssetDatabase.GetAssetPath(entry.Texture);
                if (string.IsNullOrEmpty(path)) continue;
                if (!(AssetImporter.GetAtPath(path) is TextureImporter importer)) continue;
                var android = importer.GetPlatformTextureSettings("Android");
                var currentFormat = EffectiveAndroidFormat(importer, android);
                if (!TryNextAstcFormat(currentFormat, out var nextFormat)) continue;
                var replacement = CreateCompressedTextureCopy(entry.Texture, entry.Texture.width,
                    entry.Texture.height, nextFormat, context);
                if (!replacement) continue;
                ApplyTextureReplacement(root, entry.Texture, replacement, context);
                actions.Add("android-compression:" + entry.Texture.name + ":" + nextFormat);
                copies++;
                changed = true;
            }
            return changed;
        }

        private static bool RemoveUnusedBlendShapes(GameObject root, ReoptimizationContext context,
            List<string> actions, CancellationToken token, out int removed)
        {
            removed = 0;
            var before = CoreAvatarAnalyzer.Analyze(root);
            var config = new OptimizationConfig
            {
                removeHiddenObjects = false,
                optimizeBlendShapes = true,
                freezeConstantBlendShapes = true,
                removeZeroDeltaBlendShapes = true,
                mergeEquivalentBlendShapes = true,
                trimUnusedSkinBones = false,
                resizeTextures = false,
                preserveBlendShapesDuringOptimization = true,
                conservativeReferenceProtection = false
            };
            var report = OptimizationPipeline.Run(root, config, DefaultOptimizationPasses.Create(config),
                token);
            var after = report.after;
            if (after.blendShapes >= before.blendShapes) return false;
            removed = before.blendShapes - after.blendShapes;
            actions.Add("blendshape-optimize:" + removed + " removed");
            return true;
        }

        private static bool DecimateMeshes(GameObject root, long target, AdoAndroidBudgetRequest request,
            ReoptimizationContext context, List<string> actions, CancellationToken token,
            out int targetTriangles)
        {
            targetTriangles = 0;
            var estimate = AdoSizeBudget.Estimate(root);
            long over = estimate.totalBytes - target;
            if (over <= 0 || estimate.meshBytes <= 0) return false;

            var before = CoreAvatarAnalyzer.Analyze(root);
            if (before.triangles <= 0) return false;
            double keep = (estimate.meshBytes - over) / (double)estimate.meshBytes;
            keep = Math.Max(0.05d, Math.Min(0.98d, keep));
            targetTriangles = (int)Math.Max(1d, Math.Floor(before.triangles * keep));

            var config = new OptimizationConfig
            {
                removeHiddenObjects = false,
                reducePolygons = true,
                decimatePolygons = true,
                decimateAutoAdjust = true,
                decimateTargetTriangles = targetTriangles,
                decimateRatio = (float)keep,
                decimatePreserveSeams = true,
                decimationQualityMode = request.decimationQuality,
                decimateUseSoftFaceProtection = request.useSoftFaceProtection,
                decimateAllowAdaptiveRelaxation = true,
                decimateRelaxBlendShapeThreshold = true,
                decimateSkipCoarseBoundaryDriftReject = true,
                preserveBlendShapesDuringOptimization = true,
                trimUnusedSkinBones = false,
                resizeTextures = false,
                conservativeReferenceProtection = false
            };
            var report = OptimizationPipeline.Run(root, config, DefaultOptimizationPasses.Create(config),
                token);
            if (report.after.triangles >= before.triangles) return false;
            actions.Add("mesh-decimate:" + before.triangles + "->" + report.after.triangles + " tris");
            return true;
        }

        private static void Finish(AdoSizeReoptimizationResult result, AdoSizeEstimate before,
            AdoSizeEstimate after, bool targetReached, bool changed, string stopReason)
        {
            result.estimatedBefore = before.totalBytes;
            result.estimatedAfter = after.totalBytes;
            result.changed = changed;
            result.stopReason = stopReason;
            if (targetReached) result.targetEstimatedBytes = after.totalBytes;
        }

        private static void ApplyTextureReplacement(GameObject root, Texture2D source, Texture2D replacement,
            ReoptimizationContext context)
        {
            if (!source || !replacement || source == replacement) return;
            context.Clones.RegisterClone(source, replacement);
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer) continue;
                var materials = renderer.sharedMaterials;
                bool changed = false;
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    var material = materials[slot];
                    if (!material) continue;
                    bool materialChanged = false;
                    foreach (string property in material.GetTexturePropertyNames())
                    {
                        if (material.GetTexture(property) != source) continue;
                        materialChanged = true;
                        break;
                    }
                    if (!materialChanged) continue;
                    var clone = EnsureMaterialClone(material, context);
                    foreach (string property in clone.GetTexturePropertyNames())
                    {
                        if (clone.GetTexture(property) == source)
                            clone.SetTexture(property, replacement);
                    }
                    materials[slot] = clone;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = materials;
            }
        }

        private static Material EnsureMaterialClone(Material material, ReoptimizationContext context)
        {
            if (context.MaterialClones.TryGetValue(material, out var clone) && clone) return clone;
            clone = UnityEngine.Object.Instantiate(material);
            clone.name = material.name + " (Size Optimized)";
            context.MaterialClones[material] = clone;
            context.Clones.RegisterClone(material, clone);
            return clone;
        }

        private static Texture2D CreateResizedTextureCopy(Texture2D source, int width, int height,
            ReoptimizationContext context)
        {
            string path = AssetDatabase.GetAssetPath(source);
            if (!string.IsNullOrEmpty(path))
            {
                var importer = AssetImporter.GetAtPath(path) as TextureImporter;
                var androidFormat = importer != null
                    ? EffectiveAndroidFormat(importer, importer.GetPlatformTextureSettings("Android"))
                    : TextureImporterFormat.ASTC_6x6;
                bool crunched = importer != null &&
                                importer.GetPlatformTextureSettings("Android").crunchedCompression;
                var assetCopy = CreateAssetTextureCopy(source, width, height, androidFormat, crunched,
                    context, source.mipmapCount > 1, out _);
                if (assetCopy) return assetCopy;
            }
            var copy = CopyTexture(source, width, height, source.mipmapCount > 1);
            if (!copy) return null;
            context.Clones.RegisterClone(source, copy);
            return copy;
        }

        private static Texture2D CreateCompressedTextureCopy(Texture2D source, int width, int height,
            TextureImporterFormat format, ReoptimizationContext context)
        {
            return CreateAssetTextureCopy(source, width, height, format, true, context,
                source.mipmapCount > 1, out _);
        }

        private static Texture2D CreateAssetTextureCopy(Texture2D source, int width, int height,
            TextureImporterFormat? androidFormat, bool crunched, ReoptimizationContext context,
            bool mipmaps, out string assetPath)
        {
            assetPath = null;
            if (!source || width <= 0 || height <= 0) return null;
            var resized = CopyTexture(source, width, height, mipmaps);
            if (!resized) return null;
            try
            {
                byte[] png;
                try { png = resized.EncodeToPNG(); }
                finally { UnityEngine.Object.DestroyImmediate(resized); }
                if (png == null || png.Length == 0) return null;

                string safeName = SanitizeFileName(source.name);
                string sourcePath = AssetDatabase.GetAssetPath(source);
                string hash = StableHash((sourcePath ?? source.name) + "|" + width + "x" + height +
                                         "|" + (androidFormat?.ToString() ?? "keep") + "|" + mipmaps);
                assetPath = GeneratedFolder + "/" + safeName + "_" + hash + ".png";
                string physicalPath = Path.Combine(Application.dataPath,
                    assetPath.Substring("Assets/".Length).Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(physicalPath) ?? Application.dataPath);
                File.WriteAllBytes(physicalPath, png);
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceUpdate);

                var sourceImporter = string.IsNullOrEmpty(sourcePath)
                    ? null
                    : AssetImporter.GetAtPath(sourcePath) as TextureImporter;
                if (!(AssetImporter.GetAtPath(assetPath) is TextureImporter importer))
                {
                    AssetDatabase.DeleteAsset(assetPath);
                    assetPath = null;
                    return null;
                }
                if (sourceImporter != null)
                {
                    importer.textureType = sourceImporter.textureType;
                    importer.sRGBTexture = sourceImporter.sRGBTexture;
                    importer.alphaSource = sourceImporter.alphaSource;
                    importer.alphaIsTransparency = sourceImporter.alphaIsTransparency;
                    importer.wrapMode = sourceImporter.wrapMode;
                    importer.filterMode = sourceImporter.filterMode;
                    importer.anisoLevel = sourceImporter.anisoLevel;
                    importer.npotScale = sourceImporter.npotScale;
                    importer.textureCompression = sourceImporter.textureCompression;
                }
                importer.mipmapEnabled = mipmaps;
                importer.maxTextureSize = Math.Max(32, Math.Max(width, height));
                var android = importer.GetPlatformTextureSettings("Android");
                android.overridden = true;
                android.maxTextureSize = Math.Max(32, Math.Max(width, height));
                android.format = androidFormat ?? ResolveEffectiveFormat(sourceImporter);
                android.crunchedCompression = crunched;
                android.compressionQuality = 100;
                importer.SetPlatformTextureSettings(android);
                importer.SaveAndReimport();

                var loaded = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
                if (!loaded)
                {
                    AssetDatabase.DeleteAsset(assetPath);
                    assetPath = null;
                    return null;
                }
                context.Clones.RegisterClone(source, loaded, assetPath);
                return loaded;
            }
            catch (Exception)
            {
                if (!string.IsNullOrEmpty(assetPath))
                {
                    try { AssetDatabase.DeleteAsset(assetPath); } catch (Exception) { }
                }
                assetPath = null;
                return null;
            }
        }

        private static Texture2D CopyTexture(Texture2D source, int width, int height, bool mipmaps)
        {
            if (!source || width <= 0 || height <= 0) return null;
            RenderTexture temporary = null;
            Texture2D copy = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                bool srgb = source.isDataSRGB;
                temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(source, temporary);
                RenderTexture.active = temporary;
                copy = new Texture2D(width, height,
                    srgb
                        ? UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB
                        : UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm,
                    mipmaps ? TextureCreationFlags.MipChain : TextureCreationFlags.None);
                copy.name = source.name + " (Size Optimized)";
                copy.wrapMode = source.wrapMode;
                copy.filterMode = source.filterMode;
                copy.anisoLevel = source.anisoLevel;
                copy.hideFlags = HideFlags.DontSave;
                copy.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                copy.Apply(mipmaps, false);
                return copy;
            }
            catch (Exception)
            {
                if (copy) UnityEngine.Object.DestroyImmediate(copy);
                return DownscaleCpu(source, width, height, mipmaps);
            }
            finally
            {
                RenderTexture.active = previous;
                if (temporary) RenderTexture.ReleaseTemporary(temporary);
            }
        }

        private static Texture2D DownscaleCpu(Texture2D source, int width, int height, bool mipmaps)
        {
            if (!source || !source.isReadable) return null;
            Color32[] pixels;
            try { pixels = source.GetPixels32(); }
            catch (Exception) { return null; }
            if (pixels == null || pixels.Length != source.width * source.height) return null;
            var scaled = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                int sourceY = Math.Min(source.height - 1, y * source.height / height);
                for (int x = 0; x < width; x++)
                {
                    int sourceX = Math.Min(source.width - 1, x * source.width / width);
                    scaled[y * width + x] = pixels[sourceY * source.width + sourceX];
                }
            }
            var texture = new Texture2D(width, height,
                source.isDataSRGB
                    ? UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SRGB
                    : UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm,
                mipmaps ? TextureCreationFlags.MipChain : TextureCreationFlags.None);
            texture.name = source.name + " (Size Optimized)";
            texture.wrapMode = source.wrapMode;
            texture.filterMode = source.filterMode;
            texture.anisoLevel = source.anisoLevel;
            texture.hideFlags = HideFlags.DontSave;
            texture.SetPixels32(scaled);
            texture.Apply(mipmaps, false);
            return texture;
        }

        private static bool IsNormalProperty(string property) =>
            property.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0 ||
            property.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0;

        private static TextureImporterFormat EffectiveAndroidFormat(TextureImporter importer,
            TextureImporterPlatformSettings android)
        {
            if (android.overridden && android.format != TextureImporterFormat.Automatic)
                return android.format;
            return ResolveEffectiveFormat(importer);
        }

        private static TextureImporterFormat ResolveEffectiveFormat(TextureImporter importer)
        {
            if (importer == null) return TextureImporterFormat.ASTC_6x6;
            switch (importer.textureCompression)
            {
                case TextureImporterCompression.Uncompressed:
                    return TextureImporterFormat.RGBA32;
                case TextureImporterCompression.CompressedHQ:
                    return TextureImporterFormat.ASTC_4x4;
                case TextureImporterCompression.CompressedLQ:
                    return TextureImporterFormat.ASTC_8x8;
                default:
                    return TextureImporterFormat.ASTC_6x6;
            }
        }

        private static bool TryNextAstcFormat(TextureImporterFormat current,
            out TextureImporterFormat next)
        {
            switch (current)
            {
                case TextureImporterFormat.ASTC_4x4: next = TextureImporterFormat.ASTC_6x6; return true;
                case TextureImporterFormat.ASTC_5x5: next = TextureImporterFormat.ASTC_6x6; return true;
                case TextureImporterFormat.ASTC_6x6: next = TextureImporterFormat.ASTC_8x8; return true;
                case TextureImporterFormat.ASTC_8x8: next = TextureImporterFormat.ASTC_10x10; return true;
                case TextureImporterFormat.ASTC_10x10: next = TextureImporterFormat.ASTC_12x12; return true;
                case TextureImporterFormat.ASTC_12x12: next = current; return false;
                default: next = TextureImporterFormat.ASTC_8x8; return true;
            }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Texture";
            var invalid = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (chars[i] != invalid[j]) continue;
                    chars[i] = '_';
                    break;
                }
            }
            string result = new string(chars).Trim();
            if (result.Length > 48) result = result.Substring(0, 48);
            return string.IsNullOrEmpty(result) ? "Texture" : result;
        }

        private static string StableHash(string value)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < value.Length; i++)
            {
                hash ^= value[i];
                hash *= 16777619u;
            }
            return hash.ToString("x8");
        }
    }
}
