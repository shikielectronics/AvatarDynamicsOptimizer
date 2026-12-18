using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using SHIKI.AvatarOptimization;

namespace SHIKI.ADO.Editor
{
    [Serializable]
    public sealed class AdoSizeContribution
    {
        public string kind = "";
        public string name = "";
        public string path = "";
        public long bytes;
        public int width;
        public int height;
        public int triangles;
        public int blendShapes;
    }

    [Serializable]
    public sealed class AdoSizeEstimate
    {
        public long textureBytes;
        public long meshBytes;
        public long animationBytes;
        public long totalBytes;
        public int textureCount;
        public int meshCount;
        public int animationClipCount;
        public readonly List<AdoSizeContribution> contributions = new List<AdoSizeContribution>();

        public long NonTextureBytes => totalBytes - textureBytes;
    }

    /// <summary>
    /// Deterministic, platform-import-aware estimate of the bytes an avatar hierarchy contributes to
    /// an asset bundle. It is intentionally a planning estimate: the VRChat SDK validates the real
    /// compressed/uncompressed bundle after the build, and <see cref="AdoSizeReoptimizer"/> uses this
    /// estimate only to decide which safe steps to apply.
    ///
    /// Formula:
    /// - Texture bytes use the Android platform override (max size and format) of a persistent
    ///   <see cref="TextureImporter"/>. Compressed formats are charged per block
    ///   (ceil(w / blockW) * ceil(h / blockH) * bytesPerBlock), uncompressed formats per pixel, and
    ///   every mip level is added when mipmaps are enabled. In-memory textures without an asset
    ///   importer are charged as RGBA32 with their current mip count.
    /// - Mesh bytes charge 12 bytes/vertex for positions, 12 for normals, 16 for tangents, 8 per UV
    ///   channel, 4 per colour channel and 16 for a four-weight skin stream. Indices use 2 bytes
    ///   below 65,536 vertices and 4 bytes above. Every BlendShape frame is charged
    ///   12 * vertexCount (position) + 12 * vertexCount (normal) + 16 * vertexCount (tangent).
    /// - Animation bytes are a rough 24 bytes/keyframe + 24 bytes/binding for float curves and
    ///   24 bytes/keyframe + 32 bytes/binding for object-reference curves.
    /// </summary>
    public static class AdoSizeBudget
    {
        private const int PositionBytes = 12;
        private const int NormalBytes = 12;
        private const int TangentBytes = 16;
        private const int UvBytes = 8;
        private const int ColorBytes = 4;
        private const int SkinBytes = 16;
        private const int BlendShapePositionBytes = 12;
        private const int BlendShapeNormalBytes = 12;
        private const int BlendShapeTangentBytes = 16;
        private const int AnimationKeyBytes = 24;
        private const int AnimationFloatBindingBytes = 24;
        private const int AnimationObjectBindingBytes = 32;

        public static AdoSizeEstimate Estimate(GameObject root)
        {
            var estimate = new AdoSizeEstimate();
            if (!root) return estimate;

            var textures = new HashSet<Texture2D>();
            var meshes = new HashSet<Mesh>();
            var clips = new HashSet<AnimationClip>();

            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (mesh) meshes.Add(mesh);
                foreach (var material in renderer.sharedMaterials)
                {
                    if (!material) continue;
                    foreach (string property in material.GetTexturePropertyNames())
                    {
                        if (material.GetTexture(property) is Texture2D texture)
                            textures.Add(texture);
                    }
                }
            }

            foreach (var animator in root.GetComponentsInChildren<Animator>(true))
            {
                if (!animator) continue;
                var controller = animator.runtimeAnimatorController;
                if (controller == null) continue;
                foreach (var clip in controller.animationClips)
                    if (clip) clips.Add(clip);
            }

            var legacyClips = AnimationUtility.GetAnimationClips(root);
            if (legacyClips != null)
                foreach (var clip in legacyClips)
                    if (clip) clips.Add(clip);

            foreach (var texture in textures)
            {
                long bytes = EstimateTextureBytes(texture);
                if (bytes <= 0) continue;
                estimate.textureBytes += bytes;
                estimate.textureCount++;
                estimate.contributions.Add(new AdoSizeContribution
                {
                    kind = "Texture",
                    name = texture.name,
                    path = AssetDatabase.GetAssetPath(texture),
                    bytes = bytes,
                    width = texture.width,
                    height = texture.height
                });
            }

            foreach (var mesh in meshes)
            {
                long bytes = EstimateMeshBytes(mesh);
                if (bytes <= 0) continue;
                estimate.meshBytes += bytes;
                estimate.meshCount++;
                estimate.contributions.Add(new AdoSizeContribution
                {
                    kind = "Mesh",
                    name = mesh.name,
                    path = AssetDatabase.GetAssetPath(mesh),
                    bytes = bytes,
                    triangles = CoreMeshUtility.CountTriangles(mesh),
                    blendShapes = mesh.blendShapeCount
                });
            }

            foreach (var clip in clips)
            {
                long bytes = EstimateClipBytes(clip);
                if (bytes <= 0) continue;
                estimate.animationBytes += bytes;
                estimate.animationClipCount++;
                estimate.contributions.Add(new AdoSizeContribution
                {
                    kind = "Animation",
                    name = clip.name,
                    path = AssetDatabase.GetAssetPath(clip),
                    bytes = bytes
                });
            }

            estimate.contributions.Sort((left, right) =>
            {
                int byKind = string.Compare(left.kind, right.kind, StringComparison.Ordinal);
                if (byKind != 0) return byKind;
                int byPath = string.Compare(left.path, right.path, StringComparison.Ordinal);
                if (byPath != 0) return byPath;
                int byName = string.Compare(left.name, right.name, StringComparison.Ordinal);
                if (byName != 0) return byName;
                return left.bytes.CompareTo(right.bytes);
            });
            estimate.totalBytes = estimate.textureBytes + estimate.meshBytes + estimate.animationBytes;
            return estimate;
        }

        public static long EstimateTextureBytes(Texture2D texture) =>
            EstimateTextureBytes(texture, texture ? texture.width : 0, texture ? texture.height : 0);

        public static long EstimateTextureBytes(Texture2D texture, int width, int height)
        {
            if (!texture) return 0;
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            bool mipmaps = texture.mipmapCount > 1;

            var importer = GetImporter(texture);
            if (importer == null)
                return SumMipLevels(width, height, mipmaps, false, 4, 1, 1, 4);

            var android = importer.GetPlatformTextureSettings("Android");
            int maxSize = importer.maxTextureSize;
            TextureImporterFormat format = ResolveFormat(importer, android);
            if (android.overridden && android.maxTextureSize > 0)
                maxSize = android.maxTextureSize;
            if (maxSize > 0)
            {
                int largest = Math.Max(width, height);
                if (largest > maxSize)
                {
                    float scale = maxSize / (float)largest;
                    width = Math.Max(1, Mathf.RoundToInt(width * scale));
                    height = Math.Max(1, Mathf.RoundToInt(height * scale));
                }
            }

            FormatSize(format, out int blockWidth, out int blockHeight, out int bytesPerBlock,
                out bool compressed, out int bytesPerPixel);
            return SumMipLevels(width, height, importer.mipmapEnabled, compressed, bytesPerPixel,
                blockWidth, blockHeight, bytesPerBlock);
        }

        public static long EstimateMeshBytes(Mesh mesh)
        {
            if (!mesh) return 0;
            int vertexCount = mesh.vertexCount;
            if (vertexCount <= 0) return 0;

            long vertexStride = PositionBytes;
            if (mesh.HasVertexAttribute(VertexAttribute.Normal)) vertexStride += NormalBytes;
            if (mesh.HasVertexAttribute(VertexAttribute.Tangent)) vertexStride += TangentBytes;
            for (int channel = 0; channel < 8; channel++)
                if (mesh.HasVertexAttribute((VertexAttribute)((int)VertexAttribute.TexCoord0 + channel)))
                    vertexStride += UvBytes;
            for (int channel = 0; channel < 8; channel++)
                if (mesh.HasVertexAttribute((VertexAttribute)((int)VertexAttribute.Color + channel)))
                    vertexStride += ColorBytes;
            if (mesh.HasVertexAttribute(VertexAttribute.BlendWeight)) vertexStride += SkinBytes;

            long total = vertexStride * vertexCount;
            bool largeIndex = mesh.indexFormat == IndexFormat.UInt32 || vertexCount > 65535;
            total += IndexCount(mesh) * (largeIndex ? 4L : 2L);

            int blendShapeCount = mesh.blendShapeCount;
            for (int shape = 0; shape < blendShapeCount; shape++)
            {
                int frames = mesh.GetBlendShapeFrameCount(shape);
                for (int frame = 0; frame < frames; frame++)
                {
                    total += (long)vertexCount *
                             (BlendShapePositionBytes + BlendShapeNormalBytes + BlendShapeTangentBytes);
                }
            }
            return total;
        }

        public static long EstimateClipBytes(AnimationClip clip)
        {
            if (!clip) return 0;
            long total = 0;
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                total += AnimationFloatBindingBytes + (curve != null ? curve.length : 0) * (long)AnimationKeyBytes;
            }
            foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                total += AnimationObjectBindingBytes + (keys != null ? keys.Length : 0) * (long)AnimationKeyBytes;
            }
            return total;
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L)
                return (bytes / (1024f * 1024f * 1024f)).ToString("0.00") + " GiB";
            if (bytes >= 1024L * 1024L)
                return (bytes / (1024f * 1024f)).ToString("0.00") + " MiB";
            if (bytes >= 1024L)
                return (bytes / 1024f).ToString("0.0") + " KiB";
            return bytes.ToString() + " B";
        }

        private static TextureImporter GetImporter(Texture2D texture)
        {
            string path = AssetDatabase.GetAssetPath(texture);
            if (string.IsNullOrEmpty(path)) return null;
            return AssetImporter.GetAtPath(path) as TextureImporter;
        }

        private static TextureImporterFormat ResolveFormat(TextureImporter importer,
            TextureImporterPlatformSettings android)
        {
            if (android.overridden && android.format != TextureImporterFormat.Automatic)
                return android.format;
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

        private static long SumMipLevels(int width, int height, bool mipmaps, bool compressed,
            int bytesPerPixel, int blockWidth, int blockHeight, int bytesPerBlock)
        {
            long total = 0;
            int w = width;
            int h = height;
            while (true)
            {
                total += compressed
                    ? (long)((w + blockWidth - 1) / blockWidth) *
                      ((h + blockHeight - 1) / blockHeight) * bytesPerBlock
                    : (long)w * h * bytesPerPixel;
                if (!mipmaps || (w == 1 && h == 1)) break;
                w = Math.Max(1, w / 2);
                h = Math.Max(1, h / 2);
            }
            return total;
        }

        private static void FormatSize(TextureImporterFormat format, out int blockWidth,
            out int blockHeight, out int bytesPerBlock, out bool compressed, out int bytesPerPixel)
        {
            blockWidth = 4;
            blockHeight = 4;
            bytesPerBlock = 8;
            bytesPerPixel = 4;
            compressed = true;
            switch (format)
            {
                case TextureImporterFormat.ASTC_4x4: blockWidth = 4; blockHeight = 4; bytesPerBlock = 16; break;
                case TextureImporterFormat.ASTC_5x5: blockWidth = 5; blockHeight = 5; bytesPerBlock = 16; break;
                case TextureImporterFormat.ASTC_6x6: blockWidth = 6; blockHeight = 6; bytesPerBlock = 16; break;
                case TextureImporterFormat.ASTC_8x8: blockWidth = 8; blockHeight = 8; bytesPerBlock = 16; break;
                case TextureImporterFormat.ASTC_10x10: blockWidth = 10; blockHeight = 10; bytesPerBlock = 16; break;
                case TextureImporterFormat.ASTC_12x12: blockWidth = 12; blockHeight = 12; bytesPerBlock = 16; break;
                case TextureImporterFormat.DXT1: blockWidth = 4; blockHeight = 4; bytesPerBlock = 8; break;
                case TextureImporterFormat.DXT5: blockWidth = 4; blockHeight = 4; bytesPerBlock = 16; break;
                case TextureImporterFormat.BC4: blockWidth = 4; blockHeight = 4; bytesPerBlock = 8; break;
                case TextureImporterFormat.BC5: blockWidth = 4; blockHeight = 4; bytesPerBlock = 16; break;
                case TextureImporterFormat.BC7: blockWidth = 4; blockHeight = 4; bytesPerBlock = 16; break;
                case TextureImporterFormat.RGBA32: Uncompressed(out compressed, out bytesPerPixel, 4); break;
                case TextureImporterFormat.RGB24: Uncompressed(out compressed, out bytesPerPixel, 3); break;
                case TextureImporterFormat.RGB16: Uncompressed(out compressed, out bytesPerPixel, 2); break;
                case TextureImporterFormat.RGBA16: Uncompressed(out compressed, out bytesPerPixel, 2); break;
                case TextureImporterFormat.Alpha8: Uncompressed(out compressed, out bytesPerPixel, 1); break;
                case TextureImporterFormat.R8: Uncompressed(out compressed, out bytesPerPixel, 1); break;
                default:
                    string name = format.ToString();
                    if (name.StartsWith("ASTC_", StringComparison.Ordinal))
                    {
                        blockWidth = 8;
                        blockHeight = 8;
                        bytesPerBlock = 16;
                    }
                    else if (name.StartsWith("ETC2", StringComparison.Ordinal))
                    {
                        blockWidth = 4;
                        blockHeight = 4;
                        bytesPerBlock = name.IndexOf("RGBA", StringComparison.Ordinal) >= 0 ? 16 : 8;
                    }
                    else if (name.StartsWith("ETC", StringComparison.Ordinal))
                    {
                        blockWidth = 4;
                        blockHeight = 4;
                        bytesPerBlock = 8;
                    }
                    else
                    {
                        Uncompressed(out compressed, out bytesPerPixel, 4);
                    }
                    break;
            }
        }

        private static void Uncompressed(out bool compressed, out int bytesPerPixel, int size)
        {
            compressed = false;
            bytesPerPixel = size;
        }

        private static long IndexCount(Mesh mesh)
        {
            long total = 0;
            for (int submesh = 0; submesh < mesh.subMeshCount; submesh++)
                total += mesh.GetIndexCount(submesh);
            return total;
        }
    }
}
