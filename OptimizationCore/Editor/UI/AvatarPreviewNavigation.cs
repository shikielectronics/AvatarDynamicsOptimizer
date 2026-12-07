using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.UI
{
    /// <summary>
    /// Distinguishes a click from a drag for the shared preview canvas. The threshold matches the
    /// Avatar Transmute optimization preview so a click that picks a bone never turns into a pan.
    /// </summary>
    public sealed class AvatarPreviewPointerTracker
    {
        public const float ClickMovementThreshold = 3f;

        private Vector2 pressPosition;
        private Vector2 accumulatedDelta;
        private bool pressed;
        private int button = -1;

        public bool IsPressed => pressed;
        public int Button => button;
        public Vector2 PressPosition => pressPosition;

        public bool IsDragging => pressed &&
            accumulatedDelta.sqrMagnitude > ClickMovementThreshold * ClickMovementThreshold;

        public void Press(Vector2 position, int mouseButton)
        {
            pressPosition = position;
            accumulatedDelta = Vector2.zero;
            pressed = true;
            button = mouseButton;
        }

        public bool Drag(Vector2 delta)
        {
            if (!pressed) return false;
            accumulatedDelta += delta;
            return accumulatedDelta.sqrMagnitude > ClickMovementThreshold * ClickMovementThreshold;
        }

        public bool Release()
        {
            bool clicked = pressed &&
                           accumulatedDelta.sqrMagnitude <= ClickMovementThreshold * ClickMovementThreshold;
            Cancel();
            return clicked;
        }

        public void Cancel()
        {
            pressed = false;
            accumulatedDelta = Vector2.zero;
            button = -1;
        }
    }

    /// <summary>
    /// Camera navigation math shared by every optimization preview. Values are identical to the
    /// Avatar Transmute preview (left/middle drag pans, right drag orbits, wheel zooms).
    /// </summary>
    public static class AvatarPreviewNavigation
    {
        public const float OrbitDegreesPerPixel = 0.45f;
        public const float ZoomExponent = 0.05f;
        public const float DefaultMinPitch = -75f;
        public const float DefaultMaxPitch = 75f;

        public static bool IsResetClick(int button, int clickCount) => button == 0 && clickCount >= 2;

        public static float ApplyZoom(float currentDistance, float wheelDeltaY, float min, float max) =>
            Mathf.Clamp(currentDistance * Mathf.Exp(wheelDeltaY * ZoomExponent), min, max);

        public static void ApplyOrbit(ref float yaw, ref float pitch, Vector2 delta,
            float minPitch = DefaultMinPitch, float maxPitch = DefaultMaxPitch)
        {
            yaw += delta.x * OrbitDegreesPerPixel;
            pitch = Mathf.Clamp(pitch - delta.y * OrbitDegreesPerPixel, minPitch, maxPitch);
        }

        public static Vector3 ApplyPan(Vector3 focus, Vector3 up, Vector3 rightAxis, float yaw,
            float distance, float viewportHeight, Vector2 delta)
        {
            Vector3 safeUp = up.sqrMagnitude > 0.001f ? up.normalized : Vector3.up;
            Vector3 right = Quaternion.AngleAxis(yaw, safeUp) * rightAxis;
            float scale = distance / Mathf.Max(viewportHeight, 1f);
            return focus + (right * delta.x + safeUp * delta.y) * scale;
        }

        /// <summary>
        /// Places the preview camera on the orbit around <paramref name="focus"/>. This is the exact
        /// composition of the Avatar Transmute preview renderer, exposed so both implementations
        /// can be pinned to the same result by an EditMode test.
        /// </summary>
        public static void ComputeCamera(Vector3 focus, Vector3 up, Vector3 rightAxis, Vector3 forward,
            float yaw, float pitch, float distance, out Vector3 position, out Quaternion rotation)
        {
            Vector3 safeUp = up.sqrMagnitude > 0.001f ? up.normalized : Vector3.up;
            var yawRotation = Quaternion.AngleAxis(yaw, safeUp);
            var right = yawRotation * rightAxis;
            var combined = Quaternion.AngleAxis(pitch, right) * yawRotation;
            var direction = combined * forward;
            position = focus + direction.normalized * distance;
            rotation = Quaternion.LookRotation(focus - position, safeUp);
        }
    }

    /// <summary>
    /// Aspect-aware framing identical to the Avatar Transmute optimization preview.
    /// </summary>
    public static class AvatarPreviewFraming
    {
        public const float FieldOfView = 30f;
        public const float DistanceScale = 1.25f;

        public static float Distance(Bounds bounds, float fieldOfView = FieldOfView, float aspect = 1f)
        {
            float radius = Mathf.Max(bounds.extents.magnitude, 0.01f);
            float halfFov = Mathf.Clamp(fieldOfView, 1f, 179f) * 0.5f * Mathf.Deg2Rad;
            float tanVertical = Mathf.Max(Mathf.Tan(halfFov), 0.001f);
            float tanHorizontal = Mathf.Max(tanVertical * Mathf.Max(aspect, 0.1f), 0.001f);
            return Mathf.Max(radius / tanVertical, radius / tanHorizontal) * DistanceScale;
        }

        public static Bounds RendererBounds(Renderer renderer)
        {
            var bounds = renderer.bounds;
            if (bounds.size.sqrMagnitude > 1e-12f) return bounds;
            Mesh mesh = renderer is SkinnedMeshRenderer skin ? skin.sharedMesh : null;
            if (!mesh)
            {
                var filter = renderer.GetComponent<MeshFilter>();
                if (filter) mesh = filter.sharedMesh;
            }
            if (!mesh) return bounds;
            var local = mesh.bounds;
            var scale = renderer.transform.lossyScale;
            var size = new Vector3(Mathf.Abs(local.size.x * scale.x), Mathf.Abs(local.size.y * scale.y),
                Mathf.Abs(local.size.z * scale.z));
            return new Bounds(renderer.transform.TransformPoint(local.center), size);
        }
    }

    /// <summary>
    /// Lighting for the shared PreviewRenderUtility. The values reproduce the LIGHT-01
    /// "normal lighting" measurement condition used by every Avatar Transmute preview.
    /// </summary>
    public static class AvatarPreviewLighting
    {
        public const float KeyIntensity = 0.9f;
        public static readonly Color KeyColor = Color.white;
        public static readonly Quaternion KeyRotation = Quaternion.Euler(35f, -150f, 0f);
        public const float FillIntensity = 0f;
        public static readonly Color FillColor = Color.white;
        public static readonly Color AmbientColor = new Color(0.45f, 0.45f, 0.45f);

        public static void Apply(PreviewRenderUtility preview)
        {
            if (preview == null) return;
            var lights = preview.lights;
            if (lights != null && lights.Length > 0 && lights[0])
            {
                lights[0].type = LightType.Directional;
                lights[0].color = KeyColor;
                lights[0].intensity = KeyIntensity;
                lights[0].shadows = LightShadows.None;
                lights[0].transform.rotation = KeyRotation;
            }
            if (lights != null && lights.Length > 1 && lights[1])
            {
                lights[1].color = FillColor;
                lights[1].intensity = FillIntensity;
                lights[1].shadows = LightShadows.None;
            }
            preview.ambientColor = AmbientColor;
        }
    }
}
