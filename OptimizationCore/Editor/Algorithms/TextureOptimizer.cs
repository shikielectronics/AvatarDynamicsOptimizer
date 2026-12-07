using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SHIKI.AvatarOptimization.Safety;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class TextureOptimizationResult
    {
        public int MaterialsCloned;
        public int UnusedPropertiesCleared;
        public int SolidTexturesReplaced;
        public int FlatNormalsReplaced;
        public int DuplicateTexturesMerged;
        public int CroppedTextures;
        public int ResizedTextures;
        public long EstimatedTextureBytes;
    }

    /// <summary>
    /// Copy-on-Write texture / VRAM optimizer. Every source material and source texture is left
    /// untouched: materials are cloned before their properties change and new textures are
    /// created for replacements. GPU readback is performed through a temporary RenderTexture so
    /// non-readable source textures are supported.
    /// </summary>
    public static class TextureOptimizer
    {
        public const int SolidReplacementSize = 4;
        private const byte UniformTolerance = 2;
        private const int CropPaddingPixels = 4;
        private const int MinimumScaledSize = 128;
        private const float CropMaxArea = 0.6f;

        private static readonly Dictionary<int, Texture2D> SolidCache = new Dictionary<int, Texture2D>();
        private static readonly Dictionary<bool, Texture2D> FlatNormalCache = new Dictionary<bool, Texture2D>();

        public static TextureOptimizationResult Optimize(GameObject root, OptimizationConfig config,
            AvatarReferenceGraph graph, OptimizationReport report, AssetCloneRegistry cloneRegistry,
            CancellationToken cancellationToken = default)
        {
            if (!root) throw new ArgumentNullException(nameof(root));
            config ??= new OptimizationConfig();
            cloneRegistry ??= new AssetCloneRegistry();

            var result = new TextureOptimizationResult();
            if (!config.optimizeTextures) return result;

            var session = new CloneSession(root, cloneRegistry);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (config.removeUnusedTextureProperties)
                    ClearUnusedProperties(session, result, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (config.simplifySolidAndFlatTextures)
                    ReplaceSolidAndFlatTextures(session, graph, result, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (config.deduplicateTextures)
                    DeduplicateTextures(session, result, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (config.cropUnusedTextureUv)
                    CropSafeUvRegions(session, graph, result, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                if (config.targetTextureMemoryMB > 0f)
                    ScaleToBudget(session, config.targetTextureMemoryMB, result, report, cancellationToken);
            }
            finally
            {
                session.Flush();
                result.MaterialsCloned = session.ClonedMaterialCount;
            }
            return result;
        }

        private const int ScreeningSize = 64;
        private const int DedupThumbnailSize = 16;

        public static bool IsSolidColor(Texture2D texture, out Color32 color, out int maxChannelDelta)
        {
            color = default;
            maxChannelDelta = 255;
            if (!texture) return false;

            // Fast GPU downsampled screening: if a 64x64 blit already exceeds UniformTolerance,
            // the full-resolution texture cannot possibly be solid.
            if (!texture.isReadable && (texture.width > ScreeningSize || texture.height > ScreeningSize))
            {
                Color32[] thumb = ReadResizedPixels(texture,
                    Math.Min(texture.width, ScreeningSize),
                    Math.Min(texture.height, ScreeningSize));
                if (thumb != null && thumb.Length > 0 && !CheckPixelsSolid(thumb, out _, out int thumbDelta))
                {
                    maxChannelDelta = thumbDelta;
                    return false;
                }
            }

            Color32[] pixels = ReadPixels(texture, out _, out _);
            if (pixels == null || pixels.Length == 0) return false;
            return CheckPixelsSolid(pixels, out color, out maxChannelDelta);
        }

        private static bool CheckPixelsSolid(Color32[] pixels, out Color32 color, out int maxChannelDelta)
        {
            color = pixels[0];
            int r0 = color.r, g0 = color.g, b0 = color.b, a0 = color.a;
            int maxDelta = 0;
            for (int i = 1; i < pixels.Length; i++)
            {
                Color32 p = pixels[i];
                int dr = p.r - r0; if (dr < 0) dr = -dr;
                int dg = p.g - g0; if (dg < 0) dg = -dg;
                int db = p.b - b0; if (db < 0) db = -db;
                int da = p.a - a0; if (da < 0) da = -da;
                int d = dr > dg ? dr : dg;
                if (db > d) d = db;
                if (da > d) d = da;
                if (d > maxDelta)
                {
                    maxDelta = d;
                    if (maxDelta > UniformTolerance) break;
                }
            }
            maxChannelDelta = maxDelta;
            return maxDelta <= UniformTolerance;
        }

        public static bool IsFlatNormal(Texture2D texture)
        {
            if (!texture) return false;

            if (!texture.isReadable && (texture.width > ScreeningSize || texture.height > ScreeningSize))
            {
                Color32[] thumb = ReadResizedPixels(texture,
                    Math.Min(texture.width, ScreeningSize),
                    Math.Min(texture.height, ScreeningSize));
                if (thumb != null && thumb.Length > 0 && !CheckPixelsFlatNormal(thumb))
                    return false;
            }

            Color32[] pixels = ReadPixels(texture, out _, out _);
            if (pixels == null || pixels.Length == 0) return false;
            return CheckPixelsFlatNormal(pixels);
        }

        private static bool CheckPixelsFlatNormal(Color32[] pixels)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 p = pixels[i];
                int dr = p.r - 128; if (dr < 0) dr = -dr;
                int dg = p.g - 128; if (dg < 0) dg = -dg;
                int db = p.b - 255; if (db < 0) db = -db;
                if (dr > UniformTolerance || dg > UniformTolerance || db > UniformTolerance) return false;
            }
            return true;
        }

        private static void ClearUnusedProperties(CloneSession session, TextureOptimizationResult result,
            CancellationToken token)
        {
            foreach (var kv in session.CurrentMaterials())
            {
                token.ThrowIfCancellationRequested();
                var material = kv.Value;
                List<string> unused = FindUnusedTextureProperties(material);
                if (unused.Count == 0) continue;

                var renderer = kv.Key.renderer;
                int slot = kv.Key.slot;
                var clone = session.EnsureClone(renderer, slot);
                foreach (string property in unused)
                {
                    if (clone.HasProperty(property) && clone.GetTexture(property))
                    {
                        clone.SetTexture(property, null);
                        result.UnusedPropertiesCleared++;
                    }
                }
            }
        }

        private static List<string> FindUnusedTextureProperties(Material material)
        {
            var unused = new List<string>();
            if (!material) return unused;
            string shaderName = material.shader ? material.shader.name : "";

            if (shaderName == "Standard" || shaderName.StartsWith("Standard ", StringComparison.Ordinal))
            {
                if (!material.IsKeywordEnabled("_EMISSION"))
                    AddIfPresent(unused, material, "_EmissionMap");
                if (!material.IsKeywordEnabled("_NORMALMAP"))
                    AddIfPresent(unused, material, "_BumpMap");
                if (!material.IsKeywordEnabled("_DETAIL_MULX2") && !material.IsKeywordEnabled("_DETAIL_SCALED"))
                {
                    AddIfPresent(unused, material, "_DetailAlbedoMap");
                    AddIfPresent(unused, material, "_DetailNormalMap");
                }
                if (!material.IsKeywordEnabled("_PARALLAXMAP"))
                    AddIfPresent(unused, material, "_ParallaxMap");
                if (!material.IsKeywordEnabled("_METALLICGLOSSMAP") &&
                    !material.IsKeywordEnabled("_METALLICSPECGLOSSMAP"))
                    AddIfPresent(unused, material, "_MetallicGlossMap");
                if (!material.IsKeywordEnabled("_OCCLUSIONMAP"))
                    AddIfPresent(unused, material, "_OcclusionMap");
                return unused;
            }

            AddToggle(unused, material, "_UseEmission", "_EmissionMap");
            AddToggle(unused, material, "_UseEmission2nd", "_Emission2ndMap");
            AddToggle(unused, material, "_UseBumpMap", "_BumpMap");
            AddToggle(unused, material, "_UseBump2ndMap", "_Bump2ndMap");
            AddToggle(unused, material, "_UseMatCap", "_MatCapTex");
            AddToggle(unused, material, "_UseMatCap2nd", "_MatCap2ndTex");
            AddToggle(unused, material, "_UseRim", "_RimColorTex");
            AddToggle(unused, material, "_UseShadow", "_ShadowColorTex");
            AddToggle(unused, material, "_UseShadow", "_Shadow2ndColorTex");
            AddToggle(unused, material, "_UseOutline", "_OutlineTex");
            AddToggle(unused, material, "_UseReflection", "_ReflectionColorTex");
            AddToggle(unused, material, "_UseLightMap", "_LightMap");
            AddToggle(unused, material, "_UseParallax", "_ParallaxMap");
            AddToggle(unused, material, "_UseShadeTex", "_ShadeTex");
            AddToggle(unused, material, "_UseGlitter", "_GlitterColorTex");
            return unused;
        }

        private static void AddIfPresent(List<string> list, Material material, string property)
        {
            if (list.Contains(property)) return;
            if (material.HasProperty(property) && material.GetTexture(property)) list.Add(property);
        }

        private static void AddToggle(List<string> list, Material material, string toggle, string property)
        {
            if (!material.HasProperty(toggle)) return;
            if (material.GetFloat(toggle) > 0.001f) return;
            AddIfPresent(list, material, property);
        }

        private static void ReplaceSolidAndFlatTextures(CloneSession session, AvatarReferenceGraph graph,
            TextureOptimizationResult result, CancellationToken token)
        {
            var replacements = new Dictionary<Texture2D, Texture2D>();
            var solidChecked = new Dictionary<Texture2D, bool>();
            var flatChecked = new Dictionary<Texture2D, bool>();

            foreach (var material in session.AllMaterials())
            {
                token.ThrowIfCancellationRequested();
                foreach (string property in material.GetTexturePropertyNames())
                {
                    if (!(material.GetTexture(property) is Texture2D texture)) continue;
                    bool isNormal = IsNormalProperty(property);
                    if (isNormal)
                    {
                        if (replacements.ContainsKey(texture)) continue;
                        if (!flatChecked.TryGetValue(texture, out bool flat))
                        {
                            flat = IsFlatNormal(texture);
                            flatChecked[texture] = flat;
                        }
                        if (flat)
                        {
                            Texture2D replacement = GetFlatNormalTexture(IsSrgb(texture));
                            replacements[texture] = replacement;
                            result.FlatNormalsReplaced++;
                        }
                        continue;
                    }

                    if (solidChecked.TryGetValue(texture, out bool solid))
                    {
                        if (solid && !replacements.ContainsKey(texture))
                        {
                            IsSolidColor(texture, out Color32 color, out _);
                            replacements[texture] = GetSolidTexture(color, IsSrgb(texture));
                            result.SolidTexturesReplaced++;
                        }
                        continue;
                    }

                    Color32 detected;
                    int delta;
                    solid = IsSolidColor(texture, out detected, out delta);
                    solidChecked[texture] = solid;
                    if (!solid) continue;
                    replacements[texture] = GetSolidTexture(detected, IsSrgb(texture));
                    result.SolidTexturesReplaced++;
                }
            }

            ApplyTextureReplacements(session, replacements);
        }

        private static void DeduplicateTextures(CloneSession session, TextureOptimizationResult result,
            CancellationToken token)
        {
            var textures = CollectTextures(session);

            var metadataCounts =
                new Dictionary<(int width, int height, int wrapMode, int filterMode, int srgb), int>();
            foreach (Texture2D texture in textures)
            {
                token.ThrowIfCancellationRequested();
                var metadata = GetTextureMetadataKey(texture);
                metadataCounts.TryGetValue(metadata, out int count);
                metadataCounts[metadata] = count + 1;
            }

            var thumbGroups = new Dictionary<string, List<Texture2D>>(StringComparer.Ordinal);
            foreach (Texture2D texture in textures)
            {
                token.ThrowIfCancellationRequested();
                if (metadataCounts[GetTextureMetadataKey(texture)] < 2) continue;
                string thumbKey = ComputeThumbnailKey(texture);
                if (thumbKey == null) continue;
                if (!thumbGroups.TryGetValue(thumbKey, out var list))
                {
                    list = new List<Texture2D>();
                    thumbGroups[thumbKey] = list;
                }
                list.Add(texture);
            }

            var groups = new Dictionary<string, List<Texture2D>>(StringComparer.Ordinal);
            foreach (var thumbGroup in thumbGroups.Values)
            {
                if (thumbGroup.Count < 2) continue;
                foreach (Texture2D texture in thumbGroup)
                {
                    token.ThrowIfCancellationRequested();
                    string key = ComputeTextureKey(texture);
                    if (key == null) continue;
                    if (!groups.TryGetValue(key, out var list))
                    {
                        list = new List<Texture2D>();
                        groups[key] = list;
                    }
                    list.Add(texture);
                }
            }

            var replacements = new Dictionary<Texture2D, Texture2D>();
            foreach (var group in groups.Values)
            {
                if (group.Count < 2) continue;
                Texture2D canonical = group[0];
                replacements[canonical] = canonical;
                for (int i = 1; i < group.Count; i++)
                    replacements[group[i]] = canonical;
                result.DuplicateTexturesMerged += group.Count - 1;
            }
            ApplyTextureReplacements(session, replacements);
        }

        private static void CropSafeUvRegions(CloneSession session, AvatarReferenceGraph graph,
            TextureOptimizationResult result, CancellationToken token)
        {
            var usages = new Dictionary<Texture2D, TextureUsage>();
            var rendererConflicts = new HashSet<Renderer>();
            var vertexOwners = new Dictionary<(Renderer, int), Texture2D>();

            foreach (var renderer in session.Renderers)
            {
                token.ThrowIfCancellationRequested();
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (graph != null && (graph.IsRendererUvAnimated(renderer) ||
                                      graph.IsRendererMaterialAnimated(renderer)))
                    continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh || !mesh.isReadable || !mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord0))
                    continue;
                var materials = session.MaterialsOf(renderer);
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    var material = materials[slot];
                    if (!material) continue;
                    if (graph != null && graph.IsProtected(material, ProtectionScope.Material)) continue;
                    if (slot >= mesh.subMeshCount || mesh.GetTopology(slot) != MeshTopology.Triangles) continue;
                    foreach (string property in material.GetTexturePropertyNames())
                    {
                        if (!IsMainTextureProperty(property)) continue;
                        if (!(material.GetTexture(property) is Texture2D texture)) continue;
                        if (!HasDefaultTiling(material, property)) continue;
                        if (!TryGetUsedUvBounds(mesh, slot, out Rect bounds)) continue;
                        if (!IsWithinUnitRange(bounds)) continue;

                        var vertexKey = (renderer, 0);
                        int[] indices = mesh.GetTriangles(slot);
                        bool conflict = false;
                        for (int i = 0; i < indices.Length; i++)
                        {
                            vertexKey = (renderer, indices[i]);
                            if (vertexOwners.TryGetValue(vertexKey, out Texture2D owner) && owner != texture)
                            {
                                conflict = true;
                                break;
                            }
                            vertexOwners[vertexKey] = texture;
                        }
                        if (conflict)
                        {
                            rendererConflicts.Add(renderer);
                            break;
                        }

                        if (!usages.TryGetValue(texture, out var usage))
                        {
                            usage = new TextureUsage(texture);
                            usages[texture] = usage;
                        }
                        usage.Add(new UsageSite(renderer, slot, material, property, bounds));
                    }
                    if (rendererConflicts.Contains(renderer)) break;
                }
            }

            if (rendererConflicts.Count > 0)
            {
                foreach (var renderer in rendererConflicts)
                {
                    var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                    if (!mesh) continue;
                    var materials = session.MaterialsOf(renderer);
                    for (int slot = 0; slot < Math.Min(materials.Length, mesh.subMeshCount); slot++)
                    {
                        var material = materials[slot];
                        if (!material) continue;
                        foreach (string property in material.GetTexturePropertyNames())
                            if (material.GetTexture(property) is Texture2D texture && usages.ContainsKey(texture))
                                usages[texture].Valid = false;
                    }
                }
            }

            var replacements = new Dictionary<Texture2D, Texture2D>();
            var meshClones = new Dictionary<Renderer, Mesh>();
            foreach (var usage in usages.Values)
            {
                token.ThrowIfCancellationRequested();
                Texture2D texture = usage.Texture;
                if (!usage.Valid || !texture) continue;
                Rect bounds = usage.Union;
                float area = Mathf.Clamp01(bounds.width) * Mathf.Clamp01(bounds.height);
                if (area >= CropMaxArea) continue;
                if (texture.width < 8 || texture.height < 8) continue;

                int x0 = Mathf.Clamp(Mathf.FloorToInt(bounds.xMin * texture.width) - CropPaddingPixels,
                    0, texture.width - 1);
                int y0 = Mathf.Clamp(Mathf.FloorToInt(bounds.yMin * texture.height) - CropPaddingPixels,
                    0, texture.height - 1);
                int x1 = Mathf.Clamp(Mathf.CeilToInt(bounds.xMax * texture.width) + CropPaddingPixels,
                    x0 + 1, texture.width);
                int y1 = Mathf.Clamp(Mathf.CeilToInt(bounds.yMax * texture.height) + CropPaddingPixels,
                    y0 + 1, texture.height);
                int cropWidth = x1 - x0;
                int cropHeight = y1 - y0;
                if (cropWidth >= texture.width && cropHeight >= texture.height) continue;

                Texture2D cropped = CropTexture(texture, x0, y0, cropWidth, cropHeight);
                if (!cropped) continue;
                session.Registry.RegisterClone(texture, cropped);
                replacements[texture] = cropped;
                result.CroppedTextures++;

                foreach (var site in usage.Sites)
                {
                    if (!meshClones.TryGetValue(site.Renderer, out Mesh clonedMesh))
                    {
                        var sourceMesh = CoreAvatarAnalyzer.MeshOf(site.Renderer);
                        if (!sourceMesh) continue;
                        clonedMesh = UnityEngine.Object.Instantiate(sourceMesh);
                        clonedMesh.name = sourceMesh.name + " (Optimized)";
                        session.Registry.RegisterClone(sourceMesh, clonedMesh);
                        meshClones[site.Renderer] = clonedMesh;
                        CoreAvatarAnalyzer.SetMesh(site.Renderer, clonedMesh);
                    }
                    RemapUvRegion(clonedMesh, site.Submesh, x0, y0, texture.width, texture.height,
                        cropWidth, cropHeight);
                }
            }

            ApplyTextureReplacements(session, replacements);
        }

        private static void ScaleToBudget(CloneSession session, float targetMegabytes,
            TextureOptimizationResult result, OptimizationReport report, CancellationToken token)
        {
            long budgetBytes = Math.Max(1L, (long)(targetMegabytes * 1024f * 1024f));
            var protectedTextures = new HashSet<Texture2D>();
            foreach (var material in session.AllMaterials())
            {
                foreach (string property in material.GetTexturePropertyNames())
                {
                    if (material.GetTexture(property) is Texture2D texture && IsProtectedTexture(texture, material))
                        protectedTextures.Add(texture);
                }
            }

            var textures = CollectTextures(session);
            if (textures.Count == 0) return;

            var entries = new List<TextureBudgetEntry>(textures.Count);
            foreach (var tex in textures)
            {
                if (!tex) continue;
                entries.Add(new TextureBudgetEntry
                {
                    Texture = tex,
                    Width = tex.width,
                    Height = tex.height,
                    HasMipmaps = tex.mipmapCount > 1,
                    Protected = protectedTextures.Contains(tex)
                });
            }

            // Plan final dimensions in memory first so each texture is downscaled on the GPU at most once.
            for (int iteration = 0; iteration < 64; iteration++)
            {
                token.ThrowIfCancellationRequested();
                long estimate = EstimatePlannedBytes(entries);
                result.EstimatedTextureBytes = estimate;
                if (estimate <= budgetBytes) break;

                int largestIdx = -1;
                int largestArea = 0;
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    if (e.Protected) continue;
                    if (e.Width <= MinimumScaledSize && e.Height <= MinimumScaledSize) continue;
                    int area = e.Width * e.Height;
                    if (area > largestArea)
                    {
                        largestArea = area;
                        largestIdx = i;
                    }
                }
                if (largestIdx < 0) break;

                var chosen = entries[largestIdx];
                int newWidth = Math.Max(MinimumScaledSize, chosen.Width / 2);
                int newHeight = Math.Max(MinimumScaledSize, chosen.Height / 2);
                if (newWidth >= chosen.Width && newHeight >= chosen.Height) break;
                chosen.Width = newWidth;
                chosen.Height = newHeight;
                chosen.HasMipmaps = false;
                chosen.Steps++;
            }

            var replacements = new Dictionary<Texture2D, Texture2D>();
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.Steps == 0) continue;
                token.ThrowIfCancellationRequested();
                Texture2D scaled = DownscaleTextureGpu(e.Texture, e.Width, e.Height);
                if (!scaled) continue;
                session.Registry.RegisterClone(e.Texture, scaled);
                replacements[e.Texture] = scaled;
                result.ResizedTextures += e.Steps;
            }
            ApplyTextureReplacements(session, replacements);

            long finalEstimate = EstimateBytes(CollectTextures(session));
            result.EstimatedTextureBytes = finalEstimate;
            if (finalEstimate > budgetBytes)
            {
                report?.Add(OptimizationSeverity.Warning, "TEXTURE_BUDGET_UNMET", "",
                    "Texture memory budget could not be reached without scaling protected face/eye textures.");
            }
        }

        private sealed class TextureBudgetEntry
        {
            public Texture2D Texture;
            public int Width;
            public int Height;
            public bool HasMipmaps;
            public bool Protected;
            public int Steps;
        }

        private static long EstimatePlannedBytes(List<TextureBudgetEntry> entries)
        {
            long total = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                long baseBytes = (long)e.Width * e.Height * 4L;
                total += e.HasMipmaps ? baseBytes * 4L / 3L : baseBytes;
            }
            return total;
        }

        private static HashSet<Texture2D> CollectTextures(CloneSession session)
        {
            var textures = new HashSet<Texture2D>();
            foreach (var material in session.AllMaterials())
                foreach (string property in material.GetTexturePropertyNames())
                    if (material.GetTexture(property) is Texture2D texture) textures.Add(texture);
            return textures;
        }

        private static long EstimateBytes(IEnumerable<Texture2D> textures)
        {
            long total = 0;
            foreach (var texture in textures)
            {
                if (!texture) continue;
                long baseBytes = (long)texture.width * texture.height * 4L;
                total += texture.mipmapCount > 1 ? baseBytes * 4L / 3L : baseBytes;
            }
            return total;
        }

        private static bool IsProtectedTexture(Texture2D texture, Material material)
        {
            string name = (texture.name + " " + (material ? material.name : "")).ToLowerInvariant();
            return name.Contains("face") || name.Contains("eye") || name.Contains("head") ||
                   name.Contains("kao") || name.Contains("瞳") || name.Contains("目");
        }

        private static void ApplyTextureReplacements(CloneSession session,
            Dictionary<Texture2D, Texture2D> replacements)
        {
            if (replacements == null || replacements.Count == 0) return;
            foreach (var replacement in replacements)
                if (replacement.Key && replacement.Value && replacement.Key != replacement.Value)
                    session.Registry.RegisterClone(replacement.Key, replacement.Value);
            foreach (var renderer in session.Renderers)
            {
                if (!renderer) continue;
                var materials = session.MaterialsOf(renderer);
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    var material = materials[slot];
                    if (!material) continue;
                    bool needsClone = false;
                    foreach (string property in material.GetTexturePropertyNames())
                    {
                        if (material.GetTexture(property) is Texture2D texture &&
                            replacements.ContainsKey(texture))
                        {
                            needsClone = true;
                            break;
                        }
                    }
                    if (!needsClone) continue;

                    var clone = session.EnsureClone(renderer, slot);
                    if (!clone) continue;
                    foreach (string property in clone.GetTexturePropertyNames())
                    {
                        if (clone.GetTexture(property) is Texture2D texture &&
                            replacements.TryGetValue(texture, out Texture2D replacement))
                            clone.SetTexture(property, replacement);
                    }
                }
            }
        }

        private static bool TryGetUsedUvBounds(Mesh mesh, int submesh, out Rect bounds)
        {
            int[] indices = mesh.GetTriangles(submesh);
            bounds = new Rect(0f, 0f, 0f, 0f);
            if (indices == null || indices.Length == 0) return false;
            var uvs = new List<Vector4>();
            mesh.GetUVs(0, uvs);
            if (uvs.Count != mesh.vertexCount) return false;

            float minX = float.MaxValue, minY = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < indices.Length; i++)
            {
                int index = indices[i];
                if ((uint)index >= (uint)uvs.Count) return false;
                Vector4 uv = uvs[index];
                if (!IsFinite(uv.x) || !IsFinite(uv.y)) return false;
                minX = Math.Min(minX, uv.x);
                minY = Math.Min(minY, uv.y);
                maxX = Math.Max(maxX, uv.x);
                maxY = Math.Max(maxY, uv.y);
            }
            if (minX > maxX || minY > maxY) return false;
            bounds = Rect.MinMaxRect(minX, minY, maxX, maxY);
            return true;
        }

        private static bool IsWithinUnitRange(Rect bounds)
        {
            const float epsilon = 1e-4f;
            return bounds.xMin >= -epsilon && bounds.yMin >= -epsilon &&
                   bounds.xMax <= 1f + epsilon && bounds.yMax <= 1f + epsilon;
        }

        private static bool HasDefaultTiling(Material material, string property)
        {
            if (!material.HasProperty(property + "_ST")) return true;
            Vector2 scale = material.GetTextureScale(property);
            Vector2 offset = material.GetTextureOffset(property);
            return Mathf.Abs(scale.x - 1f) <= 1e-4f && Mathf.Abs(scale.y - 1f) <= 1e-4f &&
                   Mathf.Abs(offset.x) <= 1e-4f && Mathf.Abs(offset.y) <= 1e-4f;
        }

        private static bool IsMainTextureProperty(string property)
        {
            return property == "_MainTex" || property == "_BaseMap" || property == "_BaseColorMap" ||
                   property.IndexOf("MainTex", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   property.IndexOf("BaseMap", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsNormalProperty(string property)
        {
            return property.IndexOf("Bump", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   property.IndexOf("Normal", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void RemapUvRegion(Mesh mesh, int submesh, int x0, int y0, int sourceWidth,
            int sourceHeight, int cropWidth, int cropHeight)
        {
            int[] indices = mesh.GetTriangles(submesh);
            var uvs = new List<Vector4>();
            mesh.GetUVs(0, uvs);
            if (uvs.Count != mesh.vertexCount) return;
            for (int i = 0; i < indices.Length; i++)
            {
                int index = indices[i];
                Vector4 uv = uvs[index];
                uv.x = (uv.x * sourceWidth - x0) / cropWidth;
                uv.y = (uv.y * sourceHeight - y0) / cropHeight;
                uvs[index] = uv;
            }
            mesh.SetUVs(0, uvs);
        }

        private static Texture2D CropTexture(Texture2D source, int x, int y, int width, int height)
        {
            if (!source || width <= 0 || height <= 0) return null;
            if (!source.isReadable)
            {
                RenderTexture temporary = null;
                RenderTexture previous = RenderTexture.active;
                try
                {
                    bool srgb = IsSrgb(source);
                    temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                        srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                    Vector2 scale = new Vector2((float)width / source.width, (float)height / source.height);
                    Vector2 offset = new Vector2((float)x / source.width, (float)y / source.height);
                    Graphics.Blit(source, temporary, scale, offset);
                    RenderTexture.active = temporary;
                    var resultTex = CreateRawTexture(width, height, srgb);
                    resultTex.name = source.name + " (Cropped)";
                    resultTex.wrapMode = source.wrapMode;
                    resultTex.filterMode = source.filterMode;
                    resultTex.anisoLevel = source.anisoLevel;
                    resultTex.hideFlags = HideFlags.DontSave;
                    resultTex.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                    resultTex.Apply(false, false);
                    return resultTex;
                }
                catch (Exception) { }
                finally
                {
                    RenderTexture.active = previous;
                    if (temporary) RenderTexture.ReleaseTemporary(temporary);
                }
            }

            Color32[] pixels = ReadPixels(source, out int sourceWidth, out _);
            if (pixels == null || pixels.Length != sourceWidth * source.height) return null;
            var cropped = new Color32[width * height];
            for (int row = 0; row < height; row++)
            {
                int sourceRow = (y + row) * sourceWidth + x;
                Array.Copy(pixels, sourceRow, cropped, row * width, width);
            }
            return CreateTexture(source, width, height, cropped, " (Cropped)");
        }

        private static Texture2D DownscaleTextureGpu(Texture2D source, int width, int height)
        {
            if (!source || width <= 0 || height <= 0) return null;
            RenderTexture temporary = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                bool srgb = IsSrgb(source);
                temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(source, temporary);
                RenderTexture.active = temporary;
                var scaled = CreateRawTexture(width, height, srgb);
                scaled.name = source.name + " (Scaled)";
                scaled.wrapMode = source.wrapMode;
                scaled.filterMode = source.filterMode;
                scaled.anisoLevel = source.anisoLevel;
                scaled.hideFlags = HideFlags.DontSave;
                scaled.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                scaled.Apply(false, false);
                return scaled;
            }
            catch (Exception)
            {
                return DownscaleTexture(source, width, height);
            }
            finally
            {
                RenderTexture.active = previous;
                if (temporary) RenderTexture.ReleaseTemporary(temporary);
            }
        }

        private static Texture2D DownscaleTexture(Texture2D source, int width, int height)
        {
            Color32[] pixels = ReadPixels(source, out int sourceWidth, out int sourceHeight);
            if (pixels == null || pixels.Length != sourceWidth * sourceHeight) return null;
            var scaled = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                int sourceY = Math.Min(sourceHeight - 1, y * sourceHeight / height);
                for (int x = 0; x < width; x++)
                {
                    int sourceX = Math.Min(sourceWidth - 1, x * sourceWidth / width);
                    scaled[y * width + x] = pixels[sourceY * sourceWidth + sourceX];
                }
            }
            return CreateTexture(source, width, height, scaled, " (Scaled)");
        }

        private static Texture2D CreateTexture(Texture2D source, int width, int height,
            Color32[] pixels, string suffix)
        {
            var texture = CreateRawTexture(width, height, IsSrgb(source));
            texture.name = source.name + suffix;
            texture.wrapMode = source.wrapMode;
            texture.filterMode = source.filterMode;
            texture.anisoLevel = source.anisoLevel;
            texture.hideFlags = HideFlags.DontSave;
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            return texture;
        }

        private static Texture2D GetSolidTexture(Color32 color, bool sRGB)
        {
            int key = (color.r << 24) | (color.g << 16) | (color.b << 8) | color.a;
            key = key * 2 + (sRGB ? 1 : 0);
            if (SolidCache.TryGetValue(key, out Texture2D cached) && cached) return cached;

            var pixels = new Color32[SolidReplacementSize * SolidReplacementSize];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = color;
            var texture = CreateRawTexture(SolidReplacementSize, SolidReplacementSize, sRGB);
            texture.name = "SHIKI_SolidTexture";
            texture.wrapMode = TextureWrapMode.Repeat;
            texture.filterMode = FilterMode.Bilinear;
            texture.hideFlags = HideFlags.DontSave;
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            SolidCache[key] = texture;
            return texture;
        }

        private static Texture2D GetFlatNormalTexture(bool sRGB)
        {
            if (FlatNormalCache.TryGetValue(sRGB, out Texture2D cached) && cached) return cached;
            var color = new Color32(128, 128, 255, 255);
            var pixels = new Color32[SolidReplacementSize * SolidReplacementSize];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = color;
            var texture = CreateRawTexture(SolidReplacementSize, SolidReplacementSize, false);
            texture.name = "SHIKI_FlatNormal";
            texture.wrapMode = TextureWrapMode.Repeat;
            texture.filterMode = FilterMode.Bilinear;
            texture.hideFlags = HideFlags.DontSave;
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            FlatNormalCache[sRGB] = texture;
            return texture;
        }

        private static (int width, int height, int wrapMode, int filterMode, int srgb)
            GetTextureMetadataKey(Texture2D texture) =>
            (texture.width, texture.height, (int)texture.wrapMode, (int)texture.filterMode,
                IsSrgb(texture) ? 1 : 0);

        private static string ComputeThumbnailKey(Texture2D texture)
        {
            int tw = Math.Min(texture.width, DedupThumbnailSize);
            int th = Math.Min(texture.height, DedupThumbnailSize);
            Color32[] pixels = ReadResizedPixels(texture, tw, th);
            if (pixels == null) return null;
            unchecked
            {
                ulong h1 = 14695981039346656037UL;
                ulong h2 = 1099511628211UL;
                for (int i = 0; i < pixels.Length; i++)
                {
                    Color32 p = pixels[i];
                    uint packed = (uint)p.r | ((uint)p.g << 8) | ((uint)p.b << 16) | ((uint)p.a << 24);
                    h1 = (h1 ^ packed) * 1099511628211UL;
                    h2 = (h2 ^ (packed * 2654435761u)) * 14695981039346656037UL;
                }
                return $"{texture.width}x{texture.height}:{(int)texture.wrapMode}:{(int)texture.filterMode}:{(IsSrgb(texture) ? 1 : 0)}:{h1:x16}:{h2:x16}";
            }
        }

        private static string ComputeTextureKey(Texture2D texture)
        {
            byte[] bytes = ReadPixelsRgbaBytes(texture, out int width, out int height);
            if (bytes == null) return null;

            string hash;
            using (var sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(bytes);
                var builder = new StringBuilder(digest.Length * 2 + 32);
                builder.Append(width).Append('x').Append(height).Append(':');
                for (int i = 0; i < digest.Length; i++) builder.Append(digest[i].ToString("x2"));
                hash = builder.ToString();
            }
            return hash + ":" + (int)texture.wrapMode + ":" + (int)texture.filterMode +
                   ":" + (IsSrgb(texture) ? 1 : 0);
        }

        private static byte[] ReadPixelsRgbaBytes(Texture2D texture, out int width, out int height)
        {
            width = texture.width;
            height = texture.height;
            if (texture.isReadable)
            {
                try
                {
                    var pixels = texture.GetPixels32();
                    if (pixels != null)
                    {
                        var bytes = new byte[pixels.Length * 4];
                        for (int i = 0; i < pixels.Length; i++)
                        {
                            Color32 p = pixels[i];
                            int o = i * 4;
                            bytes[o] = p.r; bytes[o + 1] = p.g; bytes[o + 2] = p.b; bytes[o + 3] = p.a;
                        }
                        return bytes;
                    }
                }
                catch (UnityException) { }
            }

            RenderTexture temporary = null;
            Texture2D copy = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    IsSrgb(texture) ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, temporary);
                RenderTexture.active = temporary;
                copy = CreateRawTexture(width, height, false);
                copy.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                return copy.GetRawTextureData<byte>().ToArray();
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (temporary) RenderTexture.ReleaseTemporary(temporary);
                if (copy) UnityEngine.Object.DestroyImmediate(copy);
            }
        }

        private static Color32[] ReadResizedPixels(Texture2D texture, int width, int height)
        {
            if (width <= 0 || height <= 0) return null;
            RenderTexture temporary = null;
            Texture2D copy = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    IsSrgb(texture) ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, temporary);
                RenderTexture.active = temporary;
                copy = CreateRawTexture(width, height, false);
                copy.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                return copy.GetRawTextureData<Color32>().ToArray();
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (temporary) RenderTexture.ReleaseTemporary(temporary);
                if (copy) UnityEngine.Object.DestroyImmediate(copy);
            }
        }

        private static Color32[] ReadPixels(Texture2D texture, out int width, out int height)
        {
            width = texture.width;
            height = texture.height;
            if (texture.isReadable)
            {
                try { return texture.GetPixels32(); }
                catch (UnityException) { }
            }

            RenderTexture temporary = null;
            Texture2D copy = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                temporary = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32,
                    IsSrgb(texture) ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, temporary);
                RenderTexture.active = temporary;
                copy = CreateRawTexture(width, height, false);
                copy.ReadPixels(new Rect(0f, 0f, width, height), 0, 0, false);
                return copy.GetRawTextureData<Color32>().ToArray();
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (temporary) RenderTexture.ReleaseTemporary(temporary);
                if (copy) UnityEngine.Object.DestroyImmediate(copy);
            }
        }

        private static bool IsSrgb(Texture2D texture) => texture && texture.isDataSRGB;

        private static Texture2D CreateRawTexture(int width, int height, bool srgb) =>
            new Texture2D(width, height,
                srgb ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm,
                TextureCreationFlags.None);

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class UsageSite
        {
            public readonly Renderer Renderer;
            public readonly int Submesh;
            public readonly Material Material;
            public readonly string Property;
            public readonly Rect Bounds;

            public UsageSite(Renderer renderer, int submesh, Material material, string property, Rect bounds)
            {
                Renderer = renderer;
                Submesh = submesh;
                Material = material;
                Property = property;
                Bounds = bounds;
            }
        }

        private sealed class TextureUsage
        {
            public readonly Texture2D Texture;
            public readonly List<UsageSite> Sites = new List<UsageSite>();
            public bool Valid = true;
            public Rect Union;

            public TextureUsage(Texture2D texture)
            {
                Texture = texture;
                Union = Rect.MinMaxRect(float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
            }

            public void Add(UsageSite site)
            {
                Sites.Add(site);
                Union = Rect.MinMaxRect(
                    Math.Min(Union.xMin, site.Bounds.xMin),
                    Math.Min(Union.yMin, site.Bounds.yMin),
                    Math.Max(Union.xMax, site.Bounds.xMax),
                    Math.Max(Union.yMax, site.Bounds.yMax));
            }
        }

        private sealed class CloneSession
        {
            private readonly Dictionary<Renderer, Material[]> arrays = new Dictionary<Renderer, Material[]>();
            private readonly Dictionary<Material, Material> clones = new Dictionary<Material, Material>();
            private readonly Dictionary<(Renderer, int), Material> slotClones =
                new Dictionary<(Renderer, int), Material>();
            private readonly List<Renderer> renderers = new List<Renderer>();

            public CloneSession(GameObject root, AssetCloneRegistry registry)
            {
                Registry = registry;
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (!renderer) continue;
                    renderers.Add(renderer);
                    arrays[renderer] = renderer.sharedMaterials;
                }
            }

            public AssetCloneRegistry Registry { get; }
            public IReadOnlyList<Renderer> Renderers => renderers;
            public int ClonedMaterialCount => clones.Count;

            public Material[] MaterialsOf(Renderer renderer) => arrays[renderer];

            public IEnumerable<KeyValuePair<(Renderer renderer, int slot), Material>> CurrentMaterials()
            {
                foreach (var renderer in renderers)
                {
                    var materials = arrays[renderer];
                    for (int i = 0; i < materials.Length; i++)
                        if (materials[i]) yield return new KeyValuePair<(Renderer, int), Material>((renderer, i), materials[i]);
                }
            }

            public Material EnsureClone(Renderer renderer, int slot)
            {
                if (slotClones.TryGetValue((renderer, slot), out Material existing) && existing)
                    return existing;
                var source = arrays[renderer][slot];
                if (!source) return null;
                if (!clones.TryGetValue(source, out Material clone) || !clone)
                {
                    clone = UnityEngine.Object.Instantiate(source);
                    clone.name = source.name + " (Optimized)";
                    clones[source] = clone;
                    Registry.RegisterClone(source, clone);
                }
                arrays[renderer][slot] = clone;
                slotClones[(renderer, slot)] = clone;
                return clone;
            }

            public IEnumerable<Material> ClonedMaterials()
            {
                foreach (var clone in clones.Values)
                    if (clone) yield return clone;
            }

            public IEnumerable<Material> AllMaterials()
            {
                var seen = new HashSet<Material>();
                foreach (var renderer in renderers)
                {
                    var materials = arrays[renderer];
                    for (int i = 0; i < materials.Length; i++)
                    {
                        var material = materials[i];
                        if (material && seen.Add(material)) yield return material;
                    }
                }
            }

            public void Flush()
            {
                foreach (var kv in arrays)
                {
                    if (!kv.Key) continue;
                    kv.Key.sharedMaterials = kv.Value;
                }
            }
        }
    }
}
