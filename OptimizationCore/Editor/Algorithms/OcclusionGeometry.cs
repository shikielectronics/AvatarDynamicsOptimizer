using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal struct OcclusionCoverageResult
    {
        internal bool Covered;
        internal bool Borderline;
        internal bool OpeningMiss;
        internal int SampleCount;
        internal int FailedSampleIndex;
        internal int FailedRayIndex;
        internal OcclusionMissKind MissKind;
        internal int ContactSampleCount;
    }

    internal static class OcclusionGeometry
    {
        internal static bool PositionChanges(Vector3 delta) =>
            float.IsNaN(delta.x) || float.IsNaN(delta.y) || float.IsNaN(delta.z) ||
            float.IsInfinity(delta.x) || float.IsInfinity(delta.y) || float.IsInfinity(delta.z) ||
            delta.sqrMagnitude > 1e-14f;

        internal static int ProtectSkinVertices(byte[] counts, BoneWeight1[] weights, bool[] guardedBones, bool[] protect)
        {
            if (counts.Length != protect.Length)
            {
                for (int i = 0; i < protect.Length; i++) protect[i] = true;
                return protect.Length;
            }
            int cursor = 0, invalid = 0;
            for (int i = 0; i < counts.Length; i++)
            {
                bool bad = counts[i] == 0;
                float sum = 0;
                for (int k = 0; k < counts[i]; k++)
                {
                    if (cursor >= weights.Length) { bad = true; continue; }
                    var weight = weights[cursor++];
                    int index = weight.boneIndex;
                    if (float.IsNaN(weight.weight) || float.IsInfinity(weight.weight) || weight.weight < 0)
                    { bad = true; continue; }
                    if (weight.weight == 0) continue;
                    sum += weight.weight;
                    if (index < 0 || index >= guardedBones.Length) { bad = true; continue; }
                    if (guardedBones[index]) protect[i] = true;
                }
                if (bad || sum <= 0 || float.IsInfinity(sum)) { protect[i] = true; invalid++; }
            }
            if (cursor != weights.Length)
            {
                for (int i = 0; i < protect.Length; i++) protect[i] = true;
                return protect.Length;
            }
            return invalid;
        }

        internal static Vector3 GeometricNormal(Vector3 a, Vector3 b, Vector3 c)
        {
            var cross = Vector3.Cross(b - a, c - a);
            return cross.sqrMagnitude > 1e-20f ? cross.normalized : Vector3.zero;
        }

        internal static float TriangleArea(Vector3 a, Vector3 b, Vector3 c) =>
            Vector3.Cross(b - a, c - a).magnitude * 0.5f;

        internal static int SampleCount(float area, float avatarScale, bool sole, bool dense = false, bool tightFit = false)
        {
            float spacing = Mathf.Max(0.0001f, 0.0125f * Mathf.Max(0.05f, avatarScale));
            float density = sole ? 1.75f : 1f;
            int minimum = tightFit ? 5 : 4;
            int maximum = sole ? (dense ? 96 : 64) : (dense ? 64 : 32);
            int count = Mathf.CeilToInt(Mathf.Max(0, area) * density / (spacing * spacing));
            count = Mathf.Clamp(count, minimum, maximum);
            if (dense) count = Mathf.Clamp(Mathf.Max(count + 4, Mathf.CeilToInt(count * 1.75f)), minimum, maximum);
            return count;
        }

        internal static OcclusionCoverageResult Evaluate(Vector3 a, Vector3 b, Vector3 c,
            Vector3 na, Vector3 nb, Vector3 nc, OcclusionRayTree tree, float maxDistance,
            float avatarScale, bool sole, bool dense = false, bool tightFit = false)
        {
            var result = new OcclusionCoverageResult
            {
                Covered = false,
                FailedSampleIndex = -1,
                FailedRayIndex = -1,
                MissKind = OcclusionMissKind.None
            };
            if (tree == null) return result;

            var geometricNormal = GeometricNormal(a, b, c);
            float area = TriangleArea(a, b, c);
            if (geometricNormal.sqrMagnitude < 0.5f || area <= 1e-14f)
            {
                result.FailedSampleIndex = 0;
                result.MissKind = OcclusionMissKind.InvalidRay;
                return result;
            }

            int sampleCount = SampleCount(area, avatarScale, sole, dense, tightFit);
            int requiredSideHits = dense || tightFit ? 6 : 5;
            float sampleNormalAngle = tightFit ? 30f : 45f;
            float contactTolerance = Mathf.Max(0.000001f, 0.0005f * Mathf.Max(0.05f, avatarScale));
            float minRayDistance = Mathf.Max(0.000001f, 0.00005f * Mathf.Max(0.05f, avatarScale));
            float openingProbeDistance = maxDistance + 0.005f * Mathf.Max(0.05f, avatarScale);
            bool anyBorderline = false;
            int contactCount = 0;

            for (int sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
            {
                GetSample(sampleIndex, out float wa, out float wb, out float wc);
                var point = a * wa + b * wb + c * wc;
                var normal = sole ? geometricNormal : (na * wa + nb * wb + nc * wc).normalized;
                if (normal.sqrMagnitude < 0.5f || Vector3.Dot(normal, geometricNormal) < 0)
                    normal = geometricNormal;

                bool nearContact = false;
                if (sole)
                {
                    bool forwardContact = tree.HitDetailed(point, geometricNormal, geometricNormal,
                        contactTolerance, minRayDistance, out _);
                    bool reverseContact = tree.HitDetailed(point, -geometricNormal, geometricNormal,
                        contactTolerance, minRayDistance, out _);
                    nearContact = forwardContact || reverseContact || tree.Contact(point, geometricNormal, contactTolerance);
                }
                if (nearContact)
                {
                    contactCount++;
                    anyBorderline = true;
                    continue;
                }

                var firstTangent = Vector3.Cross(normal, Mathf.Abs(normal.y) > 0.9f ? Vector3.right : Vector3.up).normalized;
                var secondTangent = Vector3.Cross(normal, firstTangent).normalized;
                if (firstTangent.sqrMagnitude < 0.5f || secondTangent.sqrMagnitude < 0.5f)
                {
                    result.FailedSampleIndex = sampleIndex;
                    result.FailedRayIndex = 0;
                    result.MissKind = OcclusionMissKind.InvalidRay;
                    return result;
                }

                bool directHit = tree.HitDetailed(point, normal, normal, maxDistance, minRayDistance, out var directMiss);
                if (directHit) continue;
                bool nearOpening = tree.NearOpening(point, openingProbeDistance, out _);
                if (directMiss == OcclusionMissKind.MaterialHole || nearOpening)
                {
                    result.SampleCount = sampleCount;
                    result.FailedSampleIndex = sampleIndex;
                    result.FailedRayIndex = 0;
                    result.MissKind = directMiss;
                    result.ContactSampleCount = contactCount;
                    result.OpeningMiss = directMiss == OcclusionMissKind.MaterialHole || nearOpening;
                    return result;
                }

                int sideHits = 0;
                OcclusionMissKind firstMissKind = directMiss;
                float radians = sampleNormalAngle * Mathf.Deg2Rad;
                float normalPart = Mathf.Cos(radians);
                float tangentPart = Mathf.Sin(radians);
                // Score the non-grazing cone as a group. One escaping direction cannot veto
                // a sample; a direct miss beside a real edge or alpha hole was kept above.
                for (int ray = 0; ray < 8; ray++)
                {
                    float angle = ray * Mathf.PI / 4f;
                    var direction = (normal * normalPart +
                        tangentPart * (firstTangent * Mathf.Cos(angle) + secondTangent * Mathf.Sin(angle))).normalized;
                    if (tree.Hit(point, direction, normal, maxDistance, minRayDistance)) sideHits++;
                }

                if (sideHits >= requiredSideHits)
                {
                    anyBorderline = true;
                    continue;
                }

                result.SampleCount = sampleCount;
                result.Borderline = sideHits == requiredSideHits - 1;
                result.FailedSampleIndex = sampleIndex;
                result.FailedRayIndex = 0;
                result.MissKind = firstMissKind;
                result.ContactSampleCount = contactCount;
                result.OpeningMiss = tree.NearOpening(point, openingProbeDistance, out _);
                return result;
            }

            result.Covered = true;
            result.Borderline = anyBorderline;
            result.SampleCount = sampleCount;
            result.ContactSampleCount = contactCount;
            return result;
        }

        // Compatibility entry point used by older call sites and focused geometry checks.
        internal static bool Covered(Vector3 a, Vector3 b, Vector3 c, Vector3 n,
            OcclusionRayTree tree, float distance) => Covered(a, b, c, n, n, n, tree, distance);

        internal static bool Covered(Vector3 a, Vector3 b, Vector3 c, Vector3 na, Vector3 nb, Vector3 nc,
            OcclusionRayTree tree, float distance, bool tightFit = false)
        {
            return Evaluate(a, b, c, na, nb, nc, tree, distance, 1f, false, false, tightFit).Covered;
        }

        private static void GetSample(int index, out float wa, out float wb, out float wc)
        {
            if (index == 0) { wa = wb = wc = 1f / 3f; return; }
            if (index == 1) { wa = 0.82f; wb = 0.09f; wc = 0.09f; return; }
            if (index == 2) { wa = 0.09f; wb = 0.82f; wc = 0.09f; return; }
            if (index == 3) { wa = 0.09f; wb = 0.09f; wc = 0.82f; return; }
            float u = Halton(index, 2);
            float v = Halton(index, 3);
            if (u + v > 1f) { u = 1f - u; v = 1f - v; }
            const float inset = 0.015f;
            u = Mathf.Lerp(inset, 1f - 2f * inset, u);
            v = Mathf.Lerp(inset, 1f - 2f * inset, v);
            if (u + v > 1f - inset)
            {
                float sum = u + v;
                u = u * (1f - inset) / sum;
                v = v * (1f - inset) / sum;
            }
            wa = 1f - u - v;
            wb = u;
            wc = v;
        }

        private static float Halton(int index, int radix)
        {
            float fraction = 1f, value = 0f;
            int current = index;
            while (current > 0)
            {
                fraction /= radix;
                value += fraction * (current % radix);
                current /= radix;
            }
            return value;
        }
    }
}
