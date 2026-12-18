using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using SHIKI.AvatarOptimization.Safety;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class MaterialOptimizationResult
    {
        public int MergedMaterials;
        public int MergedMaterialSlots;
        public int CombinedSubmeshes;
        public int AtlasGroups;
        public int AtlasMaterials;
        public int SkippedAtlasGroups;
        public readonly List<string> SkipReasons = new List<string>();
    }

    /// <summary>
    /// Copy-on-Write material optimizer: equivalent material merging, duplicate submesh
    /// collapsing and a profile-driven safe atlas builder for Standard / lilToon / MToon.
    /// Unknown shaders, protected materials, animated material slots and non-default UV
    /// tiling are skipped conservatively and reported.
    /// </summary>
    public static class MaterialOptimizer
    {
        private static readonly AtlasProfile StandardProfile =
            new AtlasProfile("Standard", new[] { "_MainTex", "_BumpMap", "_EmissionMap" });
        private static readonly AtlasProfile LilToonProfile =
            new AtlasProfile("lilToon", new[] { "_MainTex", "_BumpMap", "_EmissionMap", "_ShadeTex", "_ShadowColorTex" });
        private static readonly AtlasProfile MToonProfile =
            new AtlasProfile("MToon", new[] { "_MainTex", "_BumpMap", "_EmissionMap" });
        private static readonly AtlasProfile ToonStandardProfile =
            new AtlasProfile("VRChat/Mobile/Toon Standard", new[]
            {
                "_MainTex", "_BumpMap", "_MetallicMap", "_GlossMap", "_MatcapMask", "_EmissionMap",
                "_OcclusionMap", "_DetailMask", "_DetailAlbedoMap", "_DetailNormalMap", "_HueShiftMask",
                "_ColorMask"
            }, bakeMainColor: true, allowMaterial: ToonStandardAtlasMaterial);
        private static readonly AtlasProfile ToonStandardOutlineProfile =
            new AtlasProfile("VRChat/Mobile/Toon Standard (Outline)", new[]
            {
                "_MainTex", "_BumpMap", "_MetallicMap", "_GlossMap", "_MatcapMask", "_EmissionMap",
                "_OcclusionMap", "_DetailMask", "_DetailAlbedoMap", "_DetailNormalMap", "_HueShiftMask",
                "_OutlineMask", "_ColorMask"
            }, bakeMainColor: true, allowMaterial: ToonStandardAtlasMaterial);
        private static readonly AtlasProfile ParticleMultiplyProfile =
            new AtlasProfile("VRChat/Mobile/Particles/Multiply", new[] { "_MainTex" });
        private static readonly AtlasProfile ParticleAdditiveProfile =
            new AtlasProfile("VRChat/Mobile/Particles/Additive", new[] { "_MainTex" });
        private static readonly AtlasProfile ParticleAlphaBlendedProfile =
            new AtlasProfile("VRChat/Mobile/Particles/Alpha Blended", new[] { "_MainTex" });

        public static MaterialOptimizationResult Optimize(GameObject root, OptimizationConfig config,
            AvatarReferenceGraph graph, OptimizationReport report, AssetCloneRegistry cloneRegistry,
            CancellationToken cancellationToken = default)
        {
            if (!root) throw new ArgumentNullException(nameof(root));
            config ??= new OptimizationConfig();
            cloneRegistry ??= new AssetCloneRegistry();

            var result = new MaterialOptimizationResult();
            if (!config.optimizeMaterials) return result;

            var policies = new MaterialPolicyResolver(config);
            var session = new MaterialSession(root);
            try
            {
                if (config.mergeEquivalentMaterials)
                    MergeEquivalent(root, session, graph, policies, result, cloneRegistry, cancellationToken);

                if (config.atlasCompatibleMaterials)
                    BuildAtlases(root, session, config, graph, policies, report, cloneRegistry, result, cancellationToken);
            }
            finally
            {
                session.Flush();
            }
            return result;
        }

        private static void MergeEquivalent(GameObject root, MaterialSession session, AvatarReferenceGraph graph,
            MaterialPolicyResolver policies, MaterialOptimizationResult result, AssetCloneRegistry cloneRegistry,
            CancellationToken token)
        {
            var groups = new Dictionary<string, List<Material>>(StringComparer.Ordinal);
            foreach (var renderer in session.Renderers)
            {
                token.ThrowIfCancellationRequested();
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (graph != null && graph.IsRendererMaterialAnimated(renderer)) continue;
                if (graph != null && graph.IsProtected(renderer, ProtectionScope.MeshGeometry)) continue;
                var materials = session.MaterialsOf(renderer);
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    var material = materials[slot];
                    if (!material) continue;
                    if (graph != null && graph.IsProtected(material, ProtectionScope.Material)) continue;
                    if (policies.IsNever(material)) continue;
                    string key = BuildMaterialKey(material, null, policies.GroupOf(material));
                    if (!groups.TryGetValue(key, out var list))
                    {
                        list = new List<Material>();
                        groups[key] = list;
                    }
                    if (!list.Contains(material)) list.Add(material);
                }
            }

            var canonicalByMaterial = new Dictionary<Material, Material>();
            foreach (var group in groups.Values)
            {
                if (group.Count < 2) continue;
                Material canonical = group[0];
                for (int i = 1; i < group.Count; i++)
                {
                    canonicalByMaterial[group[i]] = canonical;
                    result.MergedMaterials++;
                }
            }
            if (canonicalByMaterial.Count == 0) return;

            foreach (var renderer in session.Renderers)
            {
                token.ThrowIfCancellationRequested();
                if (!renderer) continue;
                var materials = session.MaterialsOf(renderer);
                bool changed = false;
                for (int slot = 0; slot < materials.Length; slot++)
                {
                    if (materials[slot] && canonicalByMaterial.TryGetValue(materials[slot], out Material canonical))
                    {
                        materials[slot] = canonical;
                        result.MergedMaterialSlots++;
                        changed = true;
                    }
                }
                if (changed) CombineDuplicateSubmeshes(renderer, session, policies, cloneRegistry, result);
            }
        }

        private static void CombineDuplicateSubmeshes(Renderer renderer, MaterialSession session,
            MaterialPolicyResolver policies, AssetCloneRegistry cloneRegistry, MaterialOptimizationResult result)
        {
            var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
            if (!mesh || !mesh.isReadable) return;
            var materials = session.MaterialsOf(renderer);
            var uniqueMaterials = new List<Material>();
            var indicesPerMaterial = new List<List<int>>();
            int limit = Math.Min(materials.Length, mesh.subMeshCount);
            for (int slot = 0; slot < limit; slot++)
            {
                var material = materials[slot];
                bool never = material && policies.IsNever(material);
                int index = never ? -1 : uniqueMaterials.IndexOf(material);
                if (index < 0)
                {
                    index = uniqueMaterials.Count;
                    uniqueMaterials.Add(material);
                    indicesPerMaterial.Add(new List<int>());
                }
                indicesPerMaterial[index].AddRange(mesh.GetTriangles(slot));
            }
            if (uniqueMaterials.Count >= limit) return;

            var clone = UnityEngine.Object.Instantiate(mesh);
            clone.name = mesh.name + " (Optimized)";
            clone.subMeshCount = uniqueMaterials.Count;
            for (int i = 0; i < uniqueMaterials.Count; i++)
                clone.SetTriangles(indicesPerMaterial[i], i, false);
            CoreAvatarAnalyzer.SetMesh(renderer, clone);
            cloneRegistry.RegisterClone(mesh, clone);
            var newMaterials = new Material[uniqueMaterials.Count];
            for (int i = 0; i < newMaterials.Length; i++) newMaterials[i] = uniqueMaterials[i];
            renderer.sharedMaterials = newMaterials;
            session.ReplaceMaterials(renderer, newMaterials);
            result.CombinedSubmeshes++;
        }

        private static void BuildAtlases(GameObject root, MaterialSession session, OptimizationConfig config,
            AvatarReferenceGraph graph, MaterialPolicyResolver policies, OptimizationReport report,
            AssetCloneRegistry cloneRegistry, MaterialOptimizationResult result, CancellationToken token)
        {
            var atlasGroups = new Dictionary<string, AtlasGroup>(StringComparer.Ordinal);
            var unknownShaders = new HashSet<string>(StringComparer.Ordinal);
            var reportedSkips = new HashSet<Material>();
            var forcedGroups = new Dictionary<string, ForcedGroupState>(StringComparer.Ordinal);

            foreach (var renderer in session.Renderers)
            {
                token.ThrowIfCancellationRequested();
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                if (graph != null && graph.IsRendererMaterialAnimated(renderer)) continue;
                if (graph != null && graph.IsProtected(renderer, ProtectionScope.MeshGeometry)) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh || !mesh.isReadable) continue;
                var materials = session.MaterialsOf(renderer);
                for (int slot = 0; slot < Math.Min(materials.Length, mesh.subMeshCount); slot++)
                {
                    var material = materials[slot];
                    if (!material) continue;
                    if (graph != null && graph.IsProtected(material, ProtectionScope.Material)) continue;
                    if (policies.IsNever(material))
                    {
                        if (reportedSkips.Add(material))
                        {
                            string reason = "Material is marked Never for merging: " + material.name;
                            result.SkipReasons.Add(reason);
                            report?.Add(OptimizationSeverity.Info, "ATLAS_SKIP_NEVER",
                                material.name, reason);
                        }
                        continue;
                    }

                    var profile = ResolveProfile(material.shader);
                    if (profile == null)
                    {
                        if (unknownShaders.Add(material.shader ? material.shader.name : "null"))
                        {
                            string reason = "Unknown shader: " + (material.shader ? material.shader.name : "null");
                            result.SkipReasons.Add(reason);
                            report?.Add(OptimizationSeverity.Info, "ATLAS_SKIP_UNKNOWN_SHADER",
                                material.name, reason);
                        }
                        continue;
                    }

                    string groupId = policies.GroupOf(material);
                    if (!string.IsNullOrEmpty(groupId))
                    {
                        if (!forcedGroups.TryGetValue(groupId, out var forced))
                        {
                            forced = new ForcedGroupState();
                            forcedGroups[groupId] = forced;
                        }
                        if (!forced.Materials.Contains(material)) forced.Materials.Add(material);
                    }

                    if (profile.AllowMaterial != null && !profile.AllowMaterial(material))
                    {
                        string reason = "Material uses non-UV0 texture channels: " + material.name;
                        if (reportedSkips.Add(material))
                        {
                            result.SkipReasons.Add(reason);
                            report?.Add(OptimizationSeverity.Info, "ATLAS_SKIP_UV_CHANNEL",
                                material.name, reason);
                        }
                        continue;
                    }

                    var textures = GetAtlasTextures(material, profile);
                    if (textures.Count == 0) continue;
                    if (!HasUniformAtlasShape(textures)) continue;
                    if (!HasDefaultTilingForAll(material, textures)) continue;
                    if (!TryGetUnitUvBounds(mesh, slot, out _)) continue;

                    string key = BuildAtlasGroupKey(material, profile, textures, groupId);
                    bool isNew = !atlasGroups.TryGetValue(key, out var group);
                    if (isNew)
                    {
                        group = new AtlasGroup(key, profile, textures);
                        atlasGroups[key] = group;
                    }
                    group.Materials.Add(material);
                    if (!isNew) group.AtlasTextures.Add(textures.ToArray());
                    group.Usages.Add(new AtlasUsage(renderer, slot, material));
                }
            }

            foreach (var group in atlasGroups.Values)
            {
                token.ThrowIfCancellationRequested();
                if (group.Materials.Count < 2) continue;
                if (!TryValidateSharedVertices(group, session)) continue;
                if (!AtlasRectPacker.TryPack(group.Materials.Count, group.CellWidth, group.CellHeight,
                        config.atlasMaxSize, config.atlasPadding, out AtlasPackResult pack, out string packReason))
                {
                    result.SkippedAtlasGroups++;
                    result.SkipReasons.Add(packReason);
                    report?.Add(OptimizationSeverity.Info, "ATLAS_SKIP_MAX_SIZE",
                        group.Profile.Name, packReason);
                    continue;
                }

                var atlasTextures = BuildAtlasTextures(group, pack, cloneRegistry);
                if (atlasTextures == null)
                {
                    result.SkippedAtlasGroups++;
                    continue;
                }

                var atlasMaterial = UnityEngine.Object.Instantiate(group.Materials[0]);
                atlasMaterial.name = group.Materials[0].name + " (Atlas)";
                for (int i = 0; i < group.Profile.Slots.Length; i++)
                {
                    if (!atlasMaterial.HasProperty(group.Profile.Slots[i])) continue;
                    atlasMaterial.SetTexture(group.Profile.Slots[i], atlasTextures[i]);
                    atlasMaterial.SetTextureScale(group.Profile.Slots[i], Vector2.one);
                    atlasMaterial.SetTextureOffset(group.Profile.Slots[i], Vector2.zero);
                }
                if (group.Profile.BakeMainColor && atlasMaterial.HasProperty("_Color"))
                    atlasMaterial.SetColor("_Color", Color.white);
                cloneRegistry.RegisterClone(group.Materials[0], atlasMaterial);
                result.AtlasGroups++;
                result.AtlasMaterials += group.Materials.Count;

                var meshClones = new Dictionary<Renderer, Mesh>();
                foreach (var usage in group.Usages)
                {
                    if (!meshClones.TryGetValue(usage.Renderer, out Mesh clone))
                    {
                        var sourceMesh = CoreAvatarAnalyzer.MeshOf(usage.Renderer);
                        if (!sourceMesh) continue;
                        clone = UnityEngine.Object.Instantiate(sourceMesh);
                        clone.name = sourceMesh.name + " (Atlas)";
                        cloneRegistry.RegisterClone(sourceMesh, clone);
                        CoreAvatarAnalyzer.SetMesh(usage.Renderer, clone);
                        meshClones[usage.Renderer] = clone;
                    }
                    var placement = pack.Placements[group.Materials.IndexOf(usage.Material)];
                    RemapSubmeshUvs(clone, usage.Slot, placement.UvRect);
                    var rendererMaterials = usage.Renderer.sharedMaterials;
                    if (usage.Slot < rendererMaterials.Length)
                    {
                        rendererMaterials[usage.Slot] = atlasMaterial;
                        usage.Renderer.sharedMaterials = rendererMaterials;
                    }
                }

                foreach (var pair in meshClones)
                {
                    var applied = pair.Key.sharedMaterials;
                    session.ReplaceMaterials(pair.Key, applied);
                    CombineDuplicateSubmeshes(pair.Key, session, policies, cloneRegistry, result);
                }
            }
            ReportForcedGroupOutcomes(forcedGroups, atlasGroups, report, result);
        }

        private static void ReportForcedGroupOutcomes(Dictionary<string, ForcedGroupState> forcedGroups,
            Dictionary<string, AtlasGroup> atlasGroups, OptimizationReport report, MaterialOptimizationResult result)
        {
            if (forcedGroups.Count == 0) return;
            var placedKeys = new Dictionary<Material, string>();
            foreach (var pair in atlasGroups)
                foreach (var material in pair.Value.Materials)
                    placedKeys[material] = pair.Key;

            foreach (var pair in forcedGroups)
            {
                var state = pair.Value;
                if (state.Materials.Count < 2) continue;
                var shaders = new HashSet<string>(StringComparer.Ordinal);
                var keys = new HashSet<string>(StringComparer.Ordinal);
                int placed = 0;
                foreach (var material in state.Materials)
                {
                    shaders.Add(material && material.shader ? material.shader.name : "null");
                    if (placedKeys.TryGetValue(material, out string key))
                    {
                        keys.Add(key);
                        placed++;
                    }
                }

                string reason = null;
                if (shaders.Count > 1)
                    reason = "Material group '" + pair.Key + "' cannot be merged because its shaders differ: " +
                             string.Join(", ", shaders);
                else if (placed < state.Materials.Count)
                    reason = "Material group '" + pair.Key + "' was only partly atlased (" + placed + "/" +
                             state.Materials.Count + " materials); incompatible textures, tiling, UVs, packing or material properties stayed separate.";
                else if (keys.Count > 1)
                    reason = "Material group '" + pair.Key + "' produced " + keys.Count +
                             " atlas groups because the non-texture material properties differ.";
                if (reason == null) continue;
                result.SkipReasons.Add(reason);
                report?.Add(OptimizationSeverity.Info, "ATLAS_GROUP_INCOMPATIBLE", pair.Key, reason);
            }
        }

        private static bool TryValidateSharedVertices(AtlasGroup group, MaterialSession session)
        {
            _ = session;
            var vertexMaterial = new Dictionary<(Renderer, int), Material>();
            foreach (var usage in group.Usages)
            {
                var mesh = CoreAvatarAnalyzer.MeshOf(usage.Renderer);
                if (!mesh) return false;
                int[] indices = mesh.GetTriangles(usage.Slot);
                for (int i = 0; i < indices.Length; i++)
                {
                    var key = (usage.Renderer, indices[i]);
                    if (vertexMaterial.TryGetValue(key, out Material owner) && owner != usage.Material)
                        return false;
                    vertexMaterial[key] = usage.Material;
                }
            }
            return true;
        }

        private static Texture2D[] BuildAtlasTextures(AtlasGroup group, AtlasPackResult pack,
            AssetCloneRegistry cloneRegistry)
        {
            int slotCount = group.Profile.Slots.Length;
            var atlases = new Texture2D[slotCount];
            var sourceTextures = new Texture2D[slotCount];
            for (int slot = 0; slot < slotCount; slot++)
            {
                Texture2D source = group.AtlasTextures[0][slot];
                if (!source) continue;
                var atlas = CreateRawTexture(pack.Width, pack.Height, source.isDataSRGB);
                atlas.name = source.name + " (Atlas)";
                atlas.wrapMode = TextureWrapMode.Clamp;
                atlas.filterMode = source.filterMode;
                atlas.anisoLevel = source.anisoLevel;
                atlas.hideFlags = HideFlags.DontSave;
                var cleared = new Color32[pack.Width * pack.Height];
                atlas.SetPixels32(cleared);
                atlases[slot] = atlas;
                sourceTextures[slot] = source;
            }

            int mainSlot = Array.IndexOf(group.Profile.Slots, "_MainTex");
            for (int materialIndex = 0; materialIndex < group.Materials.Count; materialIndex++)
            {
                Texture2D[] textures = group.AtlasTextures[materialIndex];
                RectInt placement = pack.Placements[materialIndex].PixelRect;
                for (int slot = 0; slot < slotCount; slot++)
                {
                    Texture2D source = textures[slot];
                    Texture2D atlas = atlases[slot];
                    if (!source || !atlas) continue;
                    if (source.width != placement.width || source.height != placement.height)
                        return null;
                    Color32[] pixels = ReadPixels(source);
                    if (pixels == null || pixels.Length != source.width * source.height) return null;
                    if (group.Profile.BakeMainColor && slot == mainSlot && group.Materials[materialIndex])
                        MultiplyPixels(pixels, group.Materials[materialIndex].GetColor("_Color"));
                    atlas.SetPixels32(placement.x, placement.y, placement.width, placement.height, pixels);
                }
            }

            for (int slot = 0; slot < slotCount; slot++)
            {
                if (!atlases[slot]) continue;
                atlases[slot].Apply(false, false);
                if (sourceTextures[slot]) cloneRegistry.RegisterClone(sourceTextures[slot], atlases[slot]);
            }
            return atlases;
        }

        private static void RemapSubmeshUvs(Mesh mesh, int submesh, Rect uvRect)
        {
            int[] indices = mesh.GetTriangles(submesh);
            var uvs = new List<Vector4>();
            mesh.GetUVs(0, uvs);
            if (uvs.Count != mesh.vertexCount) return;
            for (int i = 0; i < indices.Length; i++)
            {
                int index = indices[i];
                Vector4 uv = uvs[index];
                uv.x = uvRect.xMin + uv.x * uvRect.width;
                uv.y = uvRect.yMin + uv.y * uvRect.height;
                uvs[index] = uv;
            }
            mesh.SetUVs(0, uvs);
        }

        private static void MultiplyPixels(Color32[] pixels, Color color)
        {
            float r = Mathf.Clamp01(color.r);
            float g = Mathf.Clamp01(color.g);
            float b = Mathf.Clamp01(color.b);
            float a = Mathf.Clamp01(color.a);
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 pixel = pixels[i];
                pixel.r = (byte)Mathf.Clamp(Mathf.RoundToInt(pixel.r * r), 0, 255);
                pixel.g = (byte)Mathf.Clamp(Mathf.RoundToInt(pixel.g * g), 0, 255);
                pixel.b = (byte)Mathf.Clamp(Mathf.RoundToInt(pixel.b * b), 0, 255);
                pixel.a = (byte)Mathf.Clamp(Mathf.RoundToInt(pixel.a * a), 0, 255);
                pixels[i] = pixel;
            }
        }

        private static bool TryGetUnitUvBounds(Mesh mesh, int submesh, out Rect bounds)
        {
            bounds = default;
            if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord0)) return false;
            int[] indices = mesh.GetTriangles(submesh);
            if (indices == null || indices.Length == 0) return false;
            var uvs = new List<Vector4>();
            mesh.GetUVs(0, uvs);
            if (uvs.Count != mesh.vertexCount) return false;
            const float epsilon = 1e-4f;
            for (int i = 0; i < indices.Length; i++)
            {
                int index = indices[i];
                if ((uint)index >= (uint)uvs.Count) return false;
                Vector4 uv = uvs[index];
                if (uv.x < -epsilon || uv.x > 1f + epsilon ||
                    uv.y < -epsilon || uv.y > 1f + epsilon) return false;
            }
            return true;
        }

        private static List<Texture2D> GetAtlasTextures(Material material, AtlasProfile profile)
        {
            var textures = new List<Texture2D>(profile.Slots.Length);
            foreach (string slot in profile.Slots)
                textures.Add(material.HasProperty(slot) ? material.GetTexture(slot) as Texture2D : null);
            return textures;
        }

        private static bool HasUniformAtlasShape(List<Texture2D> textures)
        {
            Texture2D first = null;
            int count = 0;
            for (int i = 0; i < textures.Count; i++)
            {
                Texture2D texture = textures[i];
                if (!texture) continue;
                if (!first) first = texture;
                count++;
                if (texture.width != first.width || texture.height != first.height) return false;
                if (texture.wrapMode != first.wrapMode || texture.filterMode != first.filterMode ||
                    texture.isDataSRGB != first.isDataSRGB) return false;
            }
            return count > 0 && first != null;
        }

        private static bool HasDefaultTilingForAll(Material material, List<Texture2D> textures)
        {
            foreach (var texture in textures)
            {
                if (!texture) continue;
                string property = FindPropertyForTexture(material, texture);
                if (property == null) continue;
                if (!material.HasProperty(property + "_ST")) continue;
                Vector2 scale = material.GetTextureScale(property);
                Vector2 offset = material.GetTextureOffset(property);
                if (Mathf.Abs(scale.x - 1f) > 1e-4f || Mathf.Abs(scale.y - 1f) > 1e-4f ||
                    Mathf.Abs(offset.x) > 1e-4f || Mathf.Abs(offset.y) > 1e-4f) return false;
            }
            return true;
        }

        private static string FindPropertyForTexture(Material material, Texture2D texture)
        {
            foreach (string property in material.GetTexturePropertyNames())
                if (material.GetTexture(property) == texture) return property;
            return null;
        }

        private static string BuildAtlasGroupKey(Material material, AtlasProfile profile,
            List<Texture2D> textures, string groupId)
        {
            var ignored = new HashSet<string>(profile.Slots, StringComparer.Ordinal);
            if (profile.BakeMainColor && material.HasProperty("_MainTex") && material.GetTexture("_MainTex"))
                ignored.Add("_Color");
            var builder = new StringBuilder();
            if (!string.IsNullOrEmpty(groupId)) builder.Append("group:").Append(groupId).Append('|');
            builder.Append(BuildMaterialKey(material, ignored));
            builder.Append("|atlas:");
            for (int i = 0; i < profile.Slots.Length; i++)
            {
                builder.Append(profile.Slots[i]).Append('=');
                Texture2D texture = material.HasProperty(profile.Slots[i])
                    ? material.GetTexture(profile.Slots[i]) as Texture2D : null;
                if (!texture)
                {
                    builder.Append("null;");
                    continue;
                }
                builder.Append(texture.width).Append('x').Append(texture.height)
                    .Append(':').Append((int)texture.wrapMode)
                    .Append(':').Append((int)texture.filterMode)
                    .Append(':').Append(texture.isDataSRGB ? 1 : 0).Append(';');
            }
            return builder.ToString();
        }

        private static string BuildMaterialKey(Material material, ISet<string> ignoredProperties,
            string groupId = null)
        {
            var builder = new StringBuilder(256);
            if (!string.IsNullOrEmpty(groupId)) builder.Append("group:").Append(groupId).Append('|');
            Shader shader = material.shader;
            builder.Append(shader ? shader.name : "null").Append('|');
            builder.Append(material.renderQueue).Append('|');
            string[] keywords = material.shaderKeywords;
            Array.Sort(keywords, StringComparer.Ordinal);
            for (int i = 0; i < keywords.Length; i++) builder.Append(keywords[i]).Append(',');
            builder.Append('|');
            if (shader)
            {
                int propertyCount = shader.GetPropertyCount();
                for (int i = 0; i < propertyCount; i++)
                {
                    string name = shader.GetPropertyName(i);
                    if (ignoredProperties != null && ignoredProperties.Contains(name))
                        continue;
                    ShaderPropertyType type = shader.GetPropertyType(i);
                    builder.Append(name).Append(':').Append((int)type).Append('=');
                    switch (type)
                    {
                        case ShaderPropertyType.Color:
                            AppendColor(builder, material.GetColor(name));
                            break;
                        case ShaderPropertyType.Vector:
                            AppendVector(builder, material.GetVector(name));
                            break;
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range:
                            builder.Append(material.GetFloat(name).ToString("R", CultureInfo.InvariantCulture));
                            break;
                        case ShaderPropertyType.Int:
                            builder.Append(material.GetInt(name).ToString(CultureInfo.InvariantCulture));
                            break;
                        case ShaderPropertyType.Texture:
                            var texture = material.GetTexture(name);
                            builder.Append(texture ? texture.GetInstanceID().ToString(CultureInfo.InvariantCulture) : "0");
                            Vector2 scale = material.GetTextureScale(name);
                            Vector2 offset = material.GetTextureOffset(name);
                            builder.Append(':').Append(scale.x.ToString("R", CultureInfo.InvariantCulture))
                                .Append(',').Append(scale.y.ToString("R", CultureInfo.InvariantCulture))
                                .Append(',').Append(offset.x.ToString("R", CultureInfo.InvariantCulture))
                                .Append(',').Append(offset.y.ToString("R", CultureInfo.InvariantCulture));
                            break;
                    }
                    builder.Append(';');
                }
            }
            return builder.ToString();
        }

        private static void AppendColor(StringBuilder builder, Color color)
        {
            builder.Append(color.r.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(color.g.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(color.b.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(color.a.ToString("R", CultureInfo.InvariantCulture));
        }

        private static void AppendVector(StringBuilder builder, Vector4 value)
        {
            builder.Append(value.x.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(value.y.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(value.z.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(value.w.ToString("R", CultureInfo.InvariantCulture));
        }

        private static bool ToonStandardAtlasMaterial(Material material)
        {
            if (!material) return false;
            if (material.HasProperty("_EmissionUV") && material.GetInt("_EmissionUV") != 0) return false;
            if (material.HasProperty("_DetailUV") && material.GetInt("_DetailUV") != 0) return false;
            return true;
        }

        private static AtlasProfile ResolveProfile(Shader shader)
        {
            if (!shader) return null;
            string name = shader.name;
            if (name == "VRChat/Mobile/Toon Standard")
                return ToonStandardProfile;
            if (name == "VRChat/Mobile/Toon Standard (Outline)")
                return ToonStandardOutlineProfile;
            if (name == "VRChat/Mobile/Particles/Multiply")
                return ParticleMultiplyProfile;
            if (name == "VRChat/Mobile/Particles/Additive")
                return ParticleAdditiveProfile;
            if (name == "VRChat/Mobile/Particles/Alpha Blended")
                return ParticleAlphaBlendedProfile;
            if (name == "Standard" || name.StartsWith("Standard ", StringComparison.Ordinal))
                return StandardProfile;
            if (name.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0)
                return LilToonProfile;
            if (name.IndexOf("MToon", StringComparison.OrdinalIgnoreCase) >= 0)
                return MToonProfile;
            return null;
        }

        private static Texture2D CreateRawTexture(int width, int height, bool srgb) =>
            new Texture2D(width, height,
                srgb ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm,
                TextureCreationFlags.None);

        private static Color32[] ReadPixels(Texture2D texture)
        {
            if (!texture) return null;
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
                temporary = RenderTexture.GetTemporary(texture.width, texture.height, 0,
                    RenderTextureFormat.ARGB32,
                    texture.isDataSRGB ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, temporary);
                RenderTexture.active = temporary;
                copy = CreateRawTexture(texture.width, texture.height, false);
                copy.ReadPixels(new Rect(0f, 0f, texture.width, texture.height), 0, 0, false);
                copy.Apply(false, false);
                return copy.GetPixels32();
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

        private sealed class AtlasProfile
        {
            public readonly string Name;
            public readonly string[] Slots;
            public readonly bool BakeMainColor;
            public readonly Func<Material, bool> AllowMaterial;

            public AtlasProfile(string name, string[] slots, bool bakeMainColor = false,
                Func<Material, bool> allowMaterial = null)
            {
                Name = name;
                Slots = slots;
                BakeMainColor = bakeMainColor;
                AllowMaterial = allowMaterial;
            }
        }

        private sealed class ForcedGroupState
        {
            public readonly List<Material> Materials = new List<Material>();
        }

        private sealed class MaterialPolicyResolver
        {
            private readonly OptimizationConfig config;
            private readonly Dictionary<Material, MaterialMergeRule> cache =
                new Dictionary<Material, MaterialMergeRule>();

            public MaterialPolicyResolver(OptimizationConfig config)
            {
                this.config = config ?? new OptimizationConfig();
            }

            public bool IsNever(Material material) => Resolve(material)?.policy == MaterialMergePolicy.Never;

            public string GroupOf(Material material)
            {
                var rule = Resolve(material);
                if (rule == null || rule.policy != MaterialMergePolicy.GroupWith) return "";
                return string.IsNullOrEmpty(rule.groupId) ? "__default_group__" : rule.groupId;
            }

            private MaterialMergeRule Resolve(Material material)
            {
                if (!material) return null;
                if (cache.TryGetValue(material, out var cached)) return cached;
                MaterialMergeRule resolved = null;
                if (config.excludeFromMerge != null && config.excludeFromMerge(material))
                {
                    resolved = new MaterialMergeRule { policy = MaterialMergePolicy.Never };
                }
                else if (config.materialMergeRules != null && config.materialMergeRules.Count > 0)
                {
                    string path = UnityEditor.AssetDatabase.GetAssetPath(material);
                    string guid = string.IsNullOrEmpty(path)
                        ? ""
                        : UnityEditor.AssetDatabase.AssetPathToGUID(path);
                    foreach (var rule in config.materialMergeRules)
                    {
                        if (rule == null) continue;
                        if (rule.material && rule.material == material)
                        {
                            resolved = rule;
                            break;
                        }
                        if (!string.IsNullOrEmpty(rule.materialGuid) && rule.materialGuid == guid)
                        {
                            resolved = rule;
                            break;
                        }
                        if (!string.IsNullOrEmpty(rule.materialPath) &&
                            string.Equals(rule.materialPath, path, StringComparison.OrdinalIgnoreCase))
                        {
                            resolved = rule;
                            break;
                        }
                        if (string.IsNullOrEmpty(rule.materialGuid) && string.IsNullOrEmpty(rule.materialPath) &&
                            !string.IsNullOrEmpty(rule.materialName) &&
                            string.Equals(rule.materialName, material.name, StringComparison.Ordinal))
                        {
                            resolved = rule;
                            break;
                        }
                    }
                }
                cache[material] = resolved;
                return resolved;
            }
        }

        private sealed class AtlasUsage
        {
            public readonly Renderer Renderer;
            public readonly int Slot;
            public readonly Material Material;

            public AtlasUsage(Renderer renderer, int slot, Material material)
            {
                Renderer = renderer;
                Slot = slot;
                Material = material;
            }
        }

        private sealed class AtlasGroup
        {
            public readonly string Key;
            public readonly AtlasProfile Profile;
            public readonly List<Texture2D[]> AtlasTextures = new List<Texture2D[]>();
            public readonly List<Material> Materials = new List<Material>();
            public readonly List<AtlasUsage> Usages = new List<AtlasUsage>();
            public readonly int CellWidth;
            public readonly int CellHeight;

            public AtlasGroup(string key, AtlasProfile profile)
            {
                Key = key;
                Profile = profile;
                CellWidth = 0;
                CellHeight = 0;
            }

            public AtlasGroup(string key, AtlasProfile profile, List<Texture2D> textures)
            {
                Key = key;
                Profile = profile;
                var slots = new Texture2D[profile.Slots.Length];
                for (int i = 0; i < profile.Slots.Length && i < textures.Count; i++) slots[i] = textures[i];
                AtlasTextures.Add(slots);
                Texture2D first = null;
                for (int i = 0; i < slots.Length; i++)
                    if (slots[i]) { first = slots[i]; break; }
                CellWidth = first ? first.width : 0;
                CellHeight = first ? first.height : 0;
            }
        }

        private sealed class MaterialSession
        {
            private readonly Dictionary<Renderer, Material[]> arrays = new Dictionary<Renderer, Material[]>();
            private readonly List<Renderer> renderers = new List<Renderer>();

            public MaterialSession(GameObject root)
            {
                foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (!renderer) continue;
                    renderers.Add(renderer);
                    arrays[renderer] = renderer.sharedMaterials;
                }
            }

            public IReadOnlyList<Renderer> Renderers => renderers;
            public Material[] MaterialsOf(Renderer renderer) => arrays[renderer];

            public void ReplaceMaterials(Renderer renderer, Material[] materials) =>
                arrays[renderer] = materials;

            public void Flush()
            {
                foreach (var pair in arrays)
                    if (pair.Key) pair.Key.sharedMaterials = pair.Value;
            }
        }
    }
}
