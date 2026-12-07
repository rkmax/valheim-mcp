using System;

namespace ValheimMCP
{
    /// <summary>
    ///     How far around the player get_nearby can see every object. The game only instantiates
    ///     the objects of the zones near its reference position (ZNetScene.CreateDestroyObjects via
    ///     ZDOMan.FindSectorObjects); a zone past them exists only in the save, so a wider radius
    ///     silently finds nothing there. Free of Unity types: tests/NearbyLoadTests compiles this
    ///     file on its own.
    /// </summary>
    internal static class NearbyLoadCore
    {
        public const float ZoneSize = 64f;

        /// <summary>ZoneSystem.GetZone for one axis.</summary>
        public static int ZoneOf(float coord)
        {
            return (int)Math.Floor(((double)coord + 32.0) / 64.0);
        }

        /// <summary>
        ///     Whether ZDOMan.FindSectorObjects loads the near objects of zone (zx, zz) around
        ///     the center zone: classic loads the full square of <paramref name="near" /> zones,
        ///     otherwise only the zones whose center lies within near + 0.5 zones
        ///     (ZoneSystem.ZonesWithinRadius) inside that square.
        /// </summary>
        public static bool NearZoneLoaded(int cx, int cz, int zx, int zz, int near, bool classic)
        {
            int dx = zx - cx, dz = zz - cz;
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) > near) return false;
            if (classic) return true;
            var limit = near * ZoneSize + ZoneSize * 0.5f;
            var d2 = (dx * ZoneSize) * (dx * ZoneSize) + (dz * ZoneSize) * (dz * ZoneSize);
            return d2 < limit * limit;
        }

        /// <summary>
        ///     Distance from (px, pz) within which every zone has its objects loaded, at most
        ///     <paramref name="radius" />: the distance to the nearest zone that is not loaded.
        ///     (refX, refZ) is the game's reference position, which picks the center zone.
        /// </summary>
        public static float LoadedRadius(float px, float pz, float refX, float refZ, int near, bool classic,
            float radius)
        {
            int cx = ZoneOf(refX), cz = ZoneOf(refZ);
            int x0 = ZoneOf(px - radius), x1 = ZoneOf(px + radius);
            int z0 = ZoneOf(pz - radius), z1 = ZoneOf(pz + radius);
            var best = radius;
            for (var zx = x0; zx <= x1; zx++)
            for (var zz = z0; zz <= z1; zz++)
            {
                if (NearZoneLoaded(cx, cz, zx, zz, near, classic)) continue;
                var d = DistanceToZone(px, pz, zx, zz);
                if (d < best) best = d;
            }

            return best;
        }

        private static float DistanceToZone(float px, float pz, int zx, int zz)
        {
            float minX = zx * ZoneSize - ZoneSize * 0.5f, maxX = minX + ZoneSize;
            float minZ = zz * ZoneSize - ZoneSize * 0.5f, maxZ = minZ + ZoneSize;
            var dx = Math.Max(Math.Max(minX - px, 0f), px - maxX);
            var dz = Math.Max(Math.Max(minZ - pz, 0f), pz - maxZ);
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }
    }
}
