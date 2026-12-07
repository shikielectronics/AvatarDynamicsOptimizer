using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization.Decimation
{
    /// <summary>
    /// Managed output half of the engine: rebuilds the Unity Mesh from the reduced native
    /// state (or copies the source when no reduction ran). Ownership of the new mesh moves to
    /// the caller; the input mesh is never modified.
    /// </summary>
    public static partial class DecimationEngine
    {
        private sealed class OutputGeometry
        {
            internal int ActiveCount;
            internal int[] Remap;
            internal int SubmeshCount;
            internal List<int>[] PerSubmesh;
            internal List<int> AllIndices;
            internal Vector3[] Positions;
            internal Vector3[] Normals;
            internal Vector4[] Tangents;
            internal Color[] Colors;
            internal Vector4[][] Uvs;
            internal int[] UvDimensions;
        }

        private static Mesh BuildOutput(Mesh source, ref ReductionContext context, int vertexCount,
            MeshReadData read, bool captureInputVertexMap, out int[] inputVertexToOutputVertex)
        {
            OutputGeometry geometry = BuildOutputGeometry(source, ref context, vertexCount, read);
            inputVertexToOutputVertex = captureInputVertexMap ? geometry.Remap : null;
            CompleteOutputGeometry(geometry, read);
            Mesh outputMesh = CreateOutputMesh(source, geometry);
            try
            {
                WriteBoneWeights(outputMesh, geometry.Remap, ref context);
                outputMesh.bindposes = source.bindposes;
                int frameCount = GetBlendShapeFrameCount(ref context, read);
                for (int frame = 0; frame < frameCount; frame++)
                    WriteBlendShapeFrame(outputMesh, geometry.Remap, ref context, read, read.Diagonal, frame);
                outputMesh.bounds = source.bounds;
                return outputMesh;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(outputMesh);
                throw;
            }
        }

        private static OutputGeometry BuildOutputGeometry(Mesh source, ref ReductionContext context,
            int vertexCount, MeshReadData read)
        {
            float diagonal = read.Diagonal;
            Vector3 center = read.Center;
            double dDiag = diagonal;

            int activeCount = 0;
            var remap = new int[vertexCount];
            Array.Fill(remap, -1);
            for (int i = 0; i < vertexCount; i++)
                if (context.VertexActive[i] != 0) { remap[i] = activeCount; activeCount++; }

            int submeshCount = Math.Max(1, source.subMeshCount);
            var perSubmesh = new List<int>[submeshCount];
            for (int s = 0; s < submeshCount; s++) perSubmesh[s] = new List<int>();
            var allIndices = new List<int>(context.TriCount * 3);
            for (int t = 0; t < context.Triangle.Length && t < context.TriangleCapacity; t++)
            {
                if (context.TriActive[t] == 0) continue;
                int3 tri = context.Triangle[t];
                List<int> output = perSubmesh[context.Submesh[t]];
                int ra = remap[tri.x], rb = remap[tri.y], rc = remap[tri.z];
                output.Add(ra); output.Add(rb); output.Add(rc);
                allIndices.Add(ra); allIndices.Add(rb); allIndices.Add(rc);
            }

            var positions = new Vector3[activeCount];
            var normals = new Vector3[activeCount];
            var tangents = new Vector4[activeCount];
            Color[] colors = read.HasColorsSource ? new Color[activeCount] : null;
            var uvs = new Vector4[8][];
            var uvDimensions = new int[8];
            for (int channel = 0; channel < 8; channel++)
            {
                uvDimensions[channel] = context.UvDimension[channel];
                if (uvDimensions[channel] > 0 && context.GetUv(channel).IsCreated)
                    uvs[channel] = new Vector4[activeCount];
            }
            for (int i = 0; i < vertexCount; i++)
            {
                int output = remap[i];
                if (output < 0) continue;
                double3 p = context.Position[i];
                positions[output] = new Vector3(
                    (float)(p.x * dDiag) + center.x,
                    (float)(p.y * dDiag) + center.y,
                    (float)(p.z * dDiag) + center.z);
                float4 n = context.Normal[i];
                normals[output] = new Vector3(n.x, n.y, n.z);
                if (read.HasTangentsSource && context.HasTangents)
                {
                    float4 tg = context.Tangent[i];
                    tangents[output] = new Vector4(tg.x, tg.y, tg.z, tg.w);
                }
                if (colors != null && context.HasColors)
                {
                    float4 c = context.Color[i];
                    colors[output] = new Color(c.x, c.y, c.z, c.w);
                }
                for (int channel = 0; channel < 8; channel++)
                {
                    if (uvs[channel] == null) continue;
                    uvs[channel][output] = context.GetUv(channel)[i];
                }
            }

            return new OutputGeometry
            {
                ActiveCount = activeCount,
                Remap = remap,
                SubmeshCount = submeshCount,
                PerSubmesh = perSubmesh,
                AllIndices = allIndices,
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                Colors = colors,
                Uvs = uvs,
                UvDimensions = uvDimensions
            };
        }

        private static void CompleteOutputGeometry(OutputGeometry geometry, MeshReadData read)
        {
            if (!read.HasNormalsSource)
                geometry.Normals = CalculateNormals(geometry.Positions, geometry.AllIndices);
            if (!read.HasTangentsSource)
                geometry.Tangents = CalculateTangents(geometry.Positions, geometry.Normals,
                    geometry.Uvs[0], geometry.UvDimensions[0], geometry.AllIndices);
        }

        private static Mesh CreateOutputMesh(Mesh source, OutputGeometry geometry)
        {
            var outputMesh = new Mesh
            {
                name = source.name + "_Decimated",
                indexFormat = geometry.ActiveCount > 65535 ? IndexFormat.UInt32 : source.indexFormat
            };
            try
            {
                if (geometry.ActiveCount > 0)
                    WriteVertexBuffer(outputMesh, geometry.Positions, geometry.Normals,
                        geometry.Tangents, geometry.Colors, geometry.Uvs, geometry.UvDimensions);
                outputMesh.indexFormat = geometry.ActiveCount > 65535 ? IndexFormat.UInt32 : source.indexFormat;
                outputMesh.subMeshCount = geometry.SubmeshCount;
                for (int s = 0; s < geometry.SubmeshCount; s++)
                    outputMesh.SetIndices(geometry.PerSubmesh[s].ToArray(), MeshTopology.Triangles, s, false);
                return outputMesh;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(outputMesh);
                throw;
            }
        }

        private static Mesh BuildCopy(Mesh source, int vertexCount)
        {
            var outputMesh = new Mesh
            {
                name = source.name + "_Decimated",
                indexFormat = source.indexFormat
            };
            try
            {
                var positions = source.vertices;
                var normals = source.normals;
                var tangents = source.tangents;
                var colors = source.colors;
                bool hasNormals = source.HasVertexAttribute(VertexAttribute.Normal) && normals.Length == vertexCount;
                bool hasTangents = source.HasVertexAttribute(VertexAttribute.Tangent) && tangents.Length == vertexCount;
                bool hasColors = source.HasVertexAttribute(VertexAttribute.Color) && colors.Length == vertexCount;
                var uvs = new Vector4[8][];
                var uvDimensions = new int[8];
                var flat = new List<int>();
                for (int s = 0; s < source.subMeshCount; s++) flat.AddRange(source.GetTriangles(s));
                if (!hasNormals)
                {
                    normals = CalculateSmoothNormals(positions, flat);
                    hasNormals = true;
                }
                for (int channel = 0; channel < 8; channel++)
                {
                    VertexAttribute attribute = (VertexAttribute)((int)VertexAttribute.TexCoord0 + channel);
                    if (!source.HasVertexAttribute(attribute)) continue;
                    int dimension = source.GetVertexAttributeDimension(attribute);
                    if (dimension < 1 || dimension > 4) continue;
                    var list = new List<Vector4>(vertexCount);
                    source.GetUVs(channel, list);
                    uvs[channel] = list.ToArray();
                    uvDimensions[channel] = dimension;
                }
                if (!hasTangents)
                {
                    var normal3 = new Vector3[vertexCount];
                    Array.Copy(normals, normal3, vertexCount);
                    tangents = CalculateTangents(positions, normal3, uvs[0], uvDimensions[0], flat);
                }

                var normalVectors = new Vector3[vertexCount];
                for (int i = 0; i < vertexCount; i++) normalVectors[i] = normals[i];
                var tangentVectors = new Vector4[vertexCount];
                Array.Copy(tangents, tangentVectors, vertexCount);
                Color[] colorArray = hasColors ? colors : null;
                if (vertexCount > 0)
                    WriteVertexBuffer(outputMesh, positions, normalVectors, tangentVectors, colorArray, uvs, uvDimensions);
                outputMesh.subMeshCount = Math.Max(1, source.subMeshCount);
                for (int s = 0; s < source.subMeshCount; s++)
                    outputMesh.SetIndices(source.GetTriangles(s), MeshTopology.Triangles, s, false);
                using (NativeArray<byte> counts = source.GetBonesPerVertex())
                using (NativeArray<BoneWeight1> weights = source.GetAllBoneWeights())
                {
                    if (counts.Length == vertexCount && weights.Length > 0)
                    {
                        using (var copyCounts = new NativeArray<byte>(counts, Allocator.Temp))
                        using (var copyWeights = new NativeArray<BoneWeight1>(weights, Allocator.Temp))
                            outputMesh.SetBoneWeights(copyCounts, copyWeights);
                    }
                }
                outputMesh.bindposes = source.bindposes;
                for (int s = 0; s < source.blendShapeCount; s++)
                {
                    int frames = source.GetBlendShapeFrameCount(s);
                    for (int f = 0; f < frames; f++)
                    {
                        var dv = new Vector3[vertexCount];
                        var dn = new Vector3[vertexCount];
                        var dt = new Vector3[vertexCount];
                        source.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                        outputMesh.AddBlendShapeFrame(source.GetBlendShapeName(s),
                            source.GetBlendShapeFrameWeight(s, f), dv, dn, dt);
                    }
                }
                outputMesh.bounds = source.bounds;
                return outputMesh;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(outputMesh);
                throw;
            }
        }

        private static void WriteBoneWeights(Mesh mesh, int[] remap, ref ReductionContext context)
        {
            if (!context.HasBones) return;
            int total = 0;
            for (int i = 0; i < remap.Length; i++)
                if (remap[i] >= 0) total = checked(total + Math.Min(context.BoneCount[i], context.BoneStride));
            if (total == 0) return;
            var counts = new byte[mesh.vertexCount];
            var weights = new BoneWeight1[total];
            int offset = 0;
            for (int i = 0; i < remap.Length; i++)
            {
                int output = remap[i];
                if (output < 0) continue;
                int count = Math.Min(context.BoneCount[i], context.BoneStride);
                if (count > 255) throw new InvalidOperationException("A vertex cannot have more than 255 bone influences.");
                counts[output] = (byte)count;
                int baseIndex = i * context.BoneStride;
                for (int j = 0; j < count; j++)
                {
                    weights[offset].boneIndex = (int)context.BoneIndex[baseIndex + j];
                    weights[offset].weight = context.BoneWeight[baseIndex + j];
                    offset++;
                }
            }
            using (var nativeCounts = new NativeArray<byte>(counts, Allocator.Temp))
            using (var nativeWeights = new NativeArray<BoneWeight1>(weights, Allocator.Temp))
                mesh.SetBoneWeights(nativeCounts, nativeWeights);
        }

        private static int GetBlendShapeFrameCount(ref ReductionContext context, MeshReadData read)
        {
            List<BlendShapeFrameRef> frames = read.Frames;
            if (frames == null || frames.Count == 0 || !context.DeltaVertices.IsCreated) return 0;
            return frames.Count;
        }

        private static void WriteBlendShapeFrame(Mesh mesh, int[] remap, ref ReductionContext context,
            MeshReadData read, float diagonal, int frame)
        {
            BlendShapeFrameRef info = read.Frames[frame];
            var dv = new Vector3[mesh.vertexCount];
            var dn = new Vector3[mesh.vertexCount];
            var dt = new Vector3[mesh.vertexCount];
            int offset = frame * context.VertexCount;
            for (int i = 0; i < remap.Length; i++)
            {
                int output = remap[i];
                if (output < 0) continue;
                float3 v = context.DeltaVertices[offset + i];
                dv[output] = new Vector3(v.x * diagonal, v.y * diagonal, v.z * diagonal);
                float3 n = context.DeltaNormals[offset + i];
                dn[output] = new Vector3(n.x * diagonal, n.y * diagonal, n.z * diagonal);
                float3 t = context.DeltaTangents[offset + i];
                dt[output] = new Vector3(t.x * diagonal, t.y * diagonal, t.z * diagonal);
            }
            mesh.AddBlendShapeFrame(info.Name, info.Weight, dv, dn, dt);
        }

        private static void WriteVertexBuffer(Mesh mesh, Vector3[] positions, Vector3[] normals,
            Vector4[] tangents, Color[] colors, Vector4[][] uvs, int[] uvDimensions)
        {
            var descriptors = new List<VertexAttributeDescriptor>(11)
            {
                new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
                new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4)
            };
            if (colors != null) descriptors.Add(new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.Float32, 4));
            for (int channel = 0; channel < 8; channel++)
                if (uvs[channel] != null)
                    descriptors.Add(new VertexAttributeDescriptor((VertexAttribute)((int)VertexAttribute.TexCoord0 + channel),
                        VertexAttributeFormat.Float32, uvDimensions[channel]));

            int stride = 10; // position 3, normal 3, tangent 4
            int colorOffset = -1;
            if (colors != null) { colorOffset = stride; stride += 4; }
            var uvOffsets = new int[8];
            Array.Fill(uvOffsets, -1);
            for (int c = 0; c < 8; c++)
                if (uvs[c] != null) { uvOffsets[c] = stride; stride += uvDimensions[c]; }
            Mesh.MeshDataArray writable = Mesh.AllocateWritableMeshData(1);
            bool applied = false;
            try
            {
                Mesh.MeshData meshData = writable[0];
                meshData.SetVertexBufferParams(positions.Length, descriptors.ToArray());
                NativeArray<float> data = meshData.GetVertexData<float>();
                if (data.Length != checked(positions.Length * stride))
                    throw new InvalidOperationException("Unity returned an unexpected vertex-buffer stride.");
                for (int i = 0; i < positions.Length; i++)
                {
                    int o = i * stride;
                    data[o] = positions[i].x; data[o + 1] = positions[i].y; data[o + 2] = positions[i].z;
                    data[o + 3] = normals[i].x; data[o + 4] = normals[i].y; data[o + 5] = normals[i].z;
                    data[o + 6] = tangents[i].x; data[o + 7] = tangents[i].y; data[o + 8] = tangents[i].z; data[o + 9] = tangents[i].w;
                    if (colorOffset >= 0)
                    {
                        data[o + colorOffset] = colors[i].r; data[o + colorOffset + 1] = colors[i].g;
                        data[o + colorOffset + 2] = colors[i].b; data[o + colorOffset + 3] = colors[i].a;
                    }
                    for (int c = 0; c < 8; c++)
                    {
                        int u = uvOffsets[c];
                        if (u < 0) continue;
                        Vector4 value = uvs[c][i];
                        data[o + u] = value.x;
                        if (uvDimensions[c] > 1) data[o + u + 1] = value.y;
                        if (uvDimensions[c] > 2) data[o + u + 2] = value.z;
                        if (uvDimensions[c] > 3) data[o + u + 3] = value.w;
                    }
                }
                Mesh.ApplyAndDisposeWritableMeshData(writable, mesh, MeshUpdateFlags.DontRecalculateBounds);
                applied = true;
            }
            finally
            {
                if (!applied) writable.Dispose();
            }
        }

        private static Vector3[] CalculateNormals(Vector3[] positions, List<int> indices)
        {
            var normals = new Vector3[positions.Length];
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                Vector3 n = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
                normals[a] += n; normals[b] += n; normals[c] += n;
            }
            for (int i = 0; i < normals.Length; i++)
                normals[i] = normals[i].sqrMagnitude > 1e-20f ? normals[i].normalized : Vector3.up;
            return normals;
        }

        private static Vector4[] CalculateTangents(Vector3[] positions, Vector3[] normals,
            Vector4[] uv, int uvDimension, List<int> indices)
        {
            var tangents = new Vector4[normals.Length];
            if (uv == null || uvDimension < 2 || indices.Count < 3)
            {
                for (int i = 0; i < tangents.Length; i++) tangents[i] = new Vector4(1f, 0f, 0f, 1f);
                return tangents;
            }
            var tangentS = new Vector3[normals.Length];
            var tangentT = new Vector3[normals.Length];
            for (int i = 0; i + 2 < indices.Count; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                Vector3 e1 = positions[b] - positions[a], e2 = positions[c] - positions[a];
                float s1 = uv[b].x - uv[a].x, s2 = uv[c].x - uv[a].x;
                float t1 = uv[b].y - uv[a].y, t2 = uv[c].y - uv[a].y;
                float determinant = s1 * t2 - s2 * t1;
                if (Mathf.Abs(determinant) < 1e-12f) continue;
                float inv = 1f / determinant;
                Vector3 sdir = (e1 * t2 - e2 * t1) * inv;
                Vector3 tdir = (e2 * s1 - e1 * s2) * inv;
                tangentS[a] += sdir; tangentS[b] += sdir; tangentS[c] += sdir;
                tangentT[a] += tdir; tangentT[b] += tdir; tangentT[c] += tdir;
            }
            for (int i = 0; i < tangents.Length; i++)
            {
                Vector3 t = tangentS[i] - normals[i] * Vector3.Dot(normals[i], tangentS[i]);
                if (t.sqrMagnitude > 1e-20f) t.Normalize(); else t = Vector3.right;
                float handedness = Vector3.Dot(Vector3.Cross(normals[i], t), tangentT[i]) < 0f ? -1f : 1f;
                tangents[i] = new Vector4(t.x, t.y, t.z, handedness);
            }
            return tangents;
        }
    }
}
