using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    internal sealed class StructureShapeFrame
    {
        public float Weight;
        public Vector3[] DeltaVertices;
        public Vector3[] DeltaNormals;
        public Vector3[] DeltaTangents;
    }

    internal sealed class StructureShape
    {
        public string Name;
        public readonly List<StructureShapeFrame> Frames = new List<StructureShapeFrame>();
    }

    internal static class StructureMeshUtility
    {
        public const float DeltaTolerance = 1e-5f;
        public const float ZeroDeltaTolerance = 1e-6f;

        public static List<StructureShape> LoadBlendShapes(Mesh mesh)
        {
            if (!mesh) return null;
            var shapes = new List<StructureShape>(mesh.blendShapeCount);
            for (int shapeIndex = 0; shapeIndex < mesh.blendShapeCount; shapeIndex++)
            {
                int frameCount = mesh.GetBlendShapeFrameCount(shapeIndex);
                if (frameCount <= 0) return null;

                var shape = new StructureShape { Name = mesh.GetBlendShapeName(shapeIndex) };
                for (int frameIndex = 0; frameIndex < frameCount; frameIndex++)
                {
                    var deltaVertices = new Vector3[mesh.vertexCount];
                    var deltaNormals = new Vector3[mesh.vertexCount];
                    var deltaTangents = new Vector3[mesh.vertexCount];
                    mesh.GetBlendShapeFrameVertices(shapeIndex, frameIndex, deltaVertices, deltaNormals, deltaTangents);
                    shape.Frames.Add(new StructureShapeFrame
                    {
                        Weight = mesh.GetBlendShapeFrameWeight(shapeIndex, frameIndex),
                        DeltaVertices = deltaVertices,
                        DeltaNormals = deltaNormals,
                        DeltaTangents = deltaTangents
                    });
                }
                shapes.Add(shape);
            }
            return shapes;
        }

        public static Mesh CreateBaseMesh(Mesh source, Vector3[] vertices, Vector3[] normals,
            Vector4[] tangents, string name)
        {
            if (!source || vertices == null) return null;
            var mesh = new Mesh
            {
                name = name ?? source.name,
                indexFormat = source.indexFormat
            };
            mesh.vertices = vertices;

            if (normals != null && normals.Length == vertices.Length)
                mesh.normals = normals;
            if (tangents != null && tangents.Length == vertices.Length)
                mesh.tangents = tangents;

            CopyUvChannels(source, mesh, vertices.Length);
            var colors = source.colors32;
            if (colors != null && colors.Length == vertices.Length)
                mesh.colors32 = colors;

            var boneWeights = source.boneWeights;
            if (boneWeights != null && boneWeights.Length == vertices.Length)
                mesh.boneWeights = boneWeights;
            var bindposes = source.bindposes;
            if (bindposes != null && bindposes.Length > 0)
                mesh.bindposes = bindposes;

            mesh.subMeshCount = source.subMeshCount;
            for (int submesh = 0; submesh < source.subMeshCount; submesh++)
            {
                var indices = source.GetIndices(submesh);
                mesh.SetIndices(indices, source.GetTopology(submesh), submesh, false);
            }
            mesh.bounds = source.bounds;
            return mesh;
        }

        public static Mesh CreateBaseMesh(Mesh source)
        {
            if (!source) return null;
            return CreateBaseMesh(source, source.vertices, source.normals, source.tangents, source.name);
        }

        private static void CopyUvChannels(Mesh source, Mesh target, int vertexCount)
        {
            var uv = source.uv;
            if (uv != null && uv.Length == vertexCount) target.uv = uv;
            var uv2 = source.uv2;
            if (uv2 != null && uv2.Length == vertexCount) target.uv2 = uv2;
            var uv3 = source.uv3;
            if (uv3 != null && uv3.Length == vertexCount) target.uv3 = uv3;
            var uv4 = source.uv4;
            if (uv4 != null && uv4.Length == vertexCount) target.uv4 = uv4;
            var uv5 = source.uv5;
            if (uv5 != null && uv5.Length == vertexCount) target.uv5 = uv5;
            var uv6 = source.uv6;
            if (uv6 != null && uv6.Length == vertexCount) target.uv6 = uv6;
            var uv7 = source.uv7;
            if (uv7 != null && uv7.Length == vertexCount) target.uv7 = uv7;
            var uv8 = source.uv8;
            if (uv8 != null && uv8.Length == vertexCount) target.uv8 = uv8;
        }

        public static void AddShapeToMesh(Mesh target, StructureShape shape, int vertexOffset = 0)
        {
            if (!target || shape == null || shape.Frames.Count == 0) return;
            int vertexCount = target.vertexCount;
            for (int frameIndex = 0; frameIndex < shape.Frames.Count; frameIndex++)
            {
                var frame = shape.Frames[frameIndex];
                var dv = new Vector3[vertexCount];
                var dn = new Vector3[vertexCount];
                var dt = new Vector3[vertexCount];
                int copyCount = Math.Min(vertexCount - vertexOffset, frame.DeltaVertices.Length);
                for (int i = 0; i < copyCount; i++)
                {
                    dv[vertexOffset + i] = frame.DeltaVertices[i];
                    if (frame.DeltaNormals != null && i < frame.DeltaNormals.Length)
                        dn[vertexOffset + i] = frame.DeltaNormals[i];
                    if (frame.DeltaTangents != null && i < frame.DeltaTangents.Length)
                        dt[vertexOffset + i] = frame.DeltaTangents[i];
                }
                target.AddBlendShapeFrame(shape.Name, frame.Weight, dv, dn, dt);
            }
        }

        public static bool ShapesEquivalent(StructureShape a, StructureShape b)
        {
            if (a == null || b == null) return false;
            if (a.Frames.Count != b.Frames.Count) return false;
            for (int frameIndex = 0; frameIndex < a.Frames.Count; frameIndex++)
            {
                var fa = a.Frames[frameIndex];
                var fb = b.Frames[frameIndex];
                if (Mathf.Abs(fa.Weight - fb.Weight) > DeltaTolerance) return false;
                if (!VectorsEquivalent(fa.DeltaVertices, fb.DeltaVertices)) return false;
                if (!VectorsEquivalent(fa.DeltaNormals, fb.DeltaNormals)) return false;
                if (!VectorsEquivalent(fa.DeltaTangents, fb.DeltaTangents)) return false;
            }
            return true;
        }

        public static bool IsZeroDelta(StructureShape shape)
        {
            if (shape == null) return false;
            foreach (var frame in shape.Frames)
            {
                if (!IsZero(frame.DeltaVertices)) return false;
                if (!IsZero(frame.DeltaNormals)) return false;
                if (!IsZero(frame.DeltaTangents)) return false;
            }
            return true;
        }

        public static void EvaluateShapeDelta(StructureShape shape, float weight,
            Vector3[] targetVertices, Vector3[] targetNormals, Vector4[] targetTangents)
        {
            if (shape == null || shape.Frames.Count == 0 || weight <= 0f) return;
            float clamped = Mathf.Clamp(weight, 0f, 100f);
            int frameCount = shape.Frames.Count;
            int upper = 0;
            while (upper < frameCount && clamped > shape.Frames[upper].Weight + DeltaTolerance)
                upper++;

            if (upper >= frameCount)
            {
                AccumulateFrame(shape.Frames[frameCount - 1], 1f, targetVertices, targetNormals, targetTangents);
                return;
            }

            if (upper <= 0)
            {
                float firstWeight = shape.Frames[0].Weight;
                float t = firstWeight > DeltaTolerance ? Mathf.Clamp01(clamped / firstWeight) : 1f;
                AccumulateFrame(shape.Frames[0], t, targetVertices, targetNormals, targetTangents);
                return;
            }

            var previous = shape.Frames[upper - 1];
            var next = shape.Frames[upper];
            float span = next.Weight - previous.Weight;
            float blend = span > DeltaTolerance ? Mathf.Clamp01((clamped - previous.Weight) / span) : 1f;
            AccumulateFrame(previous, 1f - blend, targetVertices, targetNormals, targetTangents);
            AccumulateFrame(next, blend, targetVertices, targetNormals, targetTangents);
        }

        private static void AccumulateFrame(StructureShapeFrame frame, float scale,
            Vector3[] targetVertices, Vector3[] targetNormals, Vector4[] targetTangents)
        {
            if (frame == null || Mathf.Approximately(scale, 0f)) return;
            int vertexCount = targetVertices?.Length ?? 0;
            int count = Math.Min(vertexCount, frame.DeltaVertices?.Length ?? 0);
            for (int i = 0; i < count; i++)
                targetVertices[i] += frame.DeltaVertices[i] * scale;

            if (targetNormals != null)
            {
                int normalCount = Math.Min(targetNormals.Length, frame.DeltaNormals?.Length ?? 0);
                for (int i = 0; i < normalCount; i++)
                    targetNormals[i] += frame.DeltaNormals[i] * scale;
            }

            if (targetTangents != null)
            {
                int tangentCount = Math.Min(targetTangents.Length, frame.DeltaTangents?.Length ?? 0);
                for (int i = 0; i < tangentCount; i++)
                {
                    var tangent = targetTangents[i];
                    tangent.x += frame.DeltaTangents[i].x * scale;
                    tangent.y += frame.DeltaTangents[i].y * scale;
                    tangent.z += frame.DeltaTangents[i].z * scale;
                    targetTangents[i] = tangent;
                }
            }
        }

        private static bool IsZero(Vector3[] values)
        {
            if (values == null) return true;
            for (int i = 0; i < values.Length; i++)
                if (values[i].sqrMagnitude > ZeroDeltaTolerance * ZeroDeltaTolerance)
                    return false;
            return true;
        }

        private static bool VectorsEquivalent(Vector3[] a, Vector3[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return (a?.Length ?? 0) == (b?.Length ?? 0);
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (Mathf.Abs(a[i].x - b[i].x) > DeltaTolerance ||
                    Mathf.Abs(a[i].y - b[i].y) > DeltaTolerance ||
                    Mathf.Abs(a[i].z - b[i].z) > DeltaTolerance)
                    return false;
            }
            return true;
        }

        public static string AnimationPath(Transform root, Transform target)
        {
            if (!root || !target) return string.Empty;
            return UnityEditor.AnimationUtility.CalculateTransformPath(target, root);
        }
    }
}
