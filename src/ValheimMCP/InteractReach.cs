using UnityEngine;

namespace ValheimMCP
{
    /// <summary>
    ///     The player's interaction reach, as <c>Player.FindHoverObject</c> applies it: an object
    ///     can be used while the eye-to-hit-point distance is under <c>m_maxInteractDistance</c>
    ///     (5 m) plus the object's <c>Hoverable.GetHoverOffset()</c>. The crosshair's hit point is
    ///     taken as the point of the object's colliders closest to the eye. MUST be called on the
    ///     main thread.
    /// </summary>
    internal static class InteractReach
    {
        /// <summary>Eye-to-object distance and the reach that applies to <paramref name="target" />.</summary>
        public static bool InRange(Player p, GameObject target, out float distance, out float reach)
        {
            var eye = p.m_eye != null ? p.m_eye.position : p.transform.position;
            distance = Distance(eye, target);
            var hover = target.GetComponentInChildren<Hoverable>() ?? target.GetComponentInParent<Hoverable>();
            reach = p.m_maxInteractDistance + (hover != null ? hover.GetHoverOffset() : 0f);
            return distance < reach;
        }

        /// <summary>Distance from the player's eye to the closest point of the object's colliders.</summary>
        public static float FromEye(Player p, GameObject target)
        {
            return Distance(p.m_eye != null ? p.m_eye.position : p.transform.position, target);
        }

        private static float Distance(Vector3 eye, GameObject target)
        {
            var best = float.PositiveInfinity;
            foreach (var c in target.GetComponentsInChildren<Collider>())
            {
                if (!c.enabled) continue;
                // ClosestPoint supports primitives and convex meshes only.
                var point = c is MeshCollider mc && !mc.convex ? c.bounds.ClosestPoint(eye) : c.ClosestPoint(eye);
                best = Mathf.Min(best, Vector3.Distance(eye, point));
            }
            return float.IsInfinity(best) ? Vector3.Distance(eye, target.transform.position) : best;
        }
    }
}
