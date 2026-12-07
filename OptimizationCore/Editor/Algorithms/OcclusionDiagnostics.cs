using System.Collections.Generic;
using System.Text;
using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal enum OcclusionDecisionStage
    {
        RemovedCandidate,
        RendererExcluded,
        RendererSkipped,
        MaterialExcluded,
        GeometryMiss,
        ShapeProtection,
        HeadProtection,
        InvalidGeometry,
        OpeningBoundary,
        BoundaryProtection,
        IslandRecheckKept,
        PoseVisible,
        ViewExposure,
        WholeMeshProtection
    }

    internal enum OcclusionMissKind
    {
        None,
        NoGeometry,
        MaterialHole,
        Backface,
        BeyondDistance,
        InvalidRay
    }

    internal sealed class OcclusionFaceDiagnostic
    {
        internal readonly int FaceIndex;
        internal readonly OcclusionDecisionStage Stage;
        internal readonly int SampleIndex;
        internal readonly int RayIndex;
        internal readonly OcclusionMissKind MissKind;
        internal readonly string Detail;

        internal OcclusionFaceDiagnostic(int faceIndex, OcclusionDecisionStage stage,
            int sampleIndex, int rayIndex, OcclusionMissKind missKind, string detail)
        {
            FaceIndex = faceIndex;
            Stage = stage;
            SampleIndex = sampleIndex;
            RayIndex = rayIndex;
            MissKind = missKind;
            Detail = detail;
        }
    }

    internal sealed class OcclusionDiagnostics
    {
        private readonly Transform root;
        private readonly Dictionary<string, Dictionary<int, OcclusionFaceDiagnostic>> faces =
            new Dictionary<string, Dictionary<int, OcclusionFaceDiagnostic>>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> rendererReasons = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<OcclusionDecisionStage, int> rendererStageCounts =
            new Dictionary<OcclusionDecisionStage, int>();

        internal OcclusionDiagnostics(GameObject root = null)
        {
            this.root = root ? root.transform : null;
        }

        internal IDictionary<string, Dictionary<int, OcclusionFaceDiagnostic>> Faces => faces;
        internal IDictionary<string, string> RendererReasons => rendererReasons;

        internal void RecordFace(Renderer renderer, int faceIndex, OcclusionDecisionStage stage,
            int sampleIndex = -1, int rayIndex = -1, OcclusionMissKind missKind = OcclusionMissKind.None,
            string detail = null)
        {
            if (!renderer) return;
            string rendererId = RendererKey(renderer);
            if (!faces.TryGetValue(rendererId, out var rendererFaces))
                faces[rendererId] = rendererFaces = new Dictionary<int, OcclusionFaceDiagnostic>();
            rendererFaces[faceIndex] = new OcclusionFaceDiagnostic(faceIndex, stage,
                sampleIndex, rayIndex, missKind, detail);
        }

        internal void RecordRenderer(Renderer renderer, OcclusionDecisionStage stage, string reason)
        {
            if (!renderer) return;
            rendererReasons[RendererKey(renderer)] = reason ?? string.Empty;
            rendererStageCounts.TryGetValue(stage, out int count);
            rendererStageCounts[stage] = count + 1;
        }

        internal bool TryGetFace(Renderer renderer, int faceIndex, out OcclusionFaceDiagnostic diagnostic)
        {
            diagnostic = null;
            return renderer && faces.TryGetValue(RendererKey(renderer), out var rendererFaces) &&
                   rendererFaces.TryGetValue(faceIndex, out diagnostic);
        }

        internal int Count(OcclusionDecisionStage stage)
        {
            int count = rendererStageCounts.TryGetValue(stage, out int rendererCount) ? rendererCount : 0;
            foreach (var rendererFaces in faces.Values)
                foreach (var face in rendererFaces.Values)
                    if (face.Stage == stage) count++;
            return count;
        }

        internal Dictionary<OcclusionDecisionStage, int> StageCounts()
        {
            var result = RendererStageCounts();
            foreach (var rendererFaces in faces.Values)
                foreach (var face in rendererFaces.Values)
                {
                    result.TryGetValue(face.Stage, out int count);
                    result[face.Stage] = count + 1;
                }
            return result;
        }

        internal Dictionary<OcclusionDecisionStage, int> FaceStageCounts()
        {
            var result = new Dictionary<OcclusionDecisionStage, int>();
            foreach (var rendererFaces in faces.Values)
                foreach (var face in rendererFaces.Values)
                {
                    result.TryGetValue(face.Stage, out int count);
                    result[face.Stage] = count + 1;
                }
            return result;
        }

        internal Dictionary<OcclusionDecisionStage, int> RendererStageCounts()
        {
            return new Dictionary<OcclusionDecisionStage, int>(rendererStageCounts);
        }

        internal string Summary()
        {
            var faceCounts = FaceStageCounts();
            var rendererCounts = RendererStageCounts();
            var summary = new StringBuilder();
            foreach (OcclusionDecisionStage stage in System.Enum.GetValues(typeof(OcclusionDecisionStage)))
            {
                if (summary.Length > 0) summary.Append(" / ");
                faceCounts.TryGetValue(stage, out int facesAtStage);
                rendererCounts.TryGetValue(stage, out int renderersAtStage);
                summary.Append(stage).Append(":faces=").Append(facesAtStage)
                    .Append(",rendererReasons=").Append(renderersAtStage);
            }
            return summary.ToString();
        }

        private string RendererKey(Renderer renderer)
        {
            if (root && renderer && renderer.transform)
            {
                string id = HierarchyId.Of(root, renderer.transform);
                var components = renderer.GetComponents<Renderer>();
                for (int i = 0; i < components.Length; i++)
                    if (components[i] == renderer)
                        return (string.IsNullOrEmpty(id) ? "." : id) + "|" + renderer.GetType().Name +
                            "|" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return renderer.GetInstanceID().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
