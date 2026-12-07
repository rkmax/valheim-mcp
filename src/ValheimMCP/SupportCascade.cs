using System;
using System.Collections.Generic;

namespace ValheimMCP
{
    /// <summary>One collider of a neighbour that a piece's support pass weighs.</summary>
    internal sealed class SupportContact
    {
        public int Piece;                     // index of the neighbour in the caller's support table
        public float Distance;                // WearNTear.UpdateSupport: COM distance + 0.1, the "d" losses multiply
        public bool Below;                    // support point under COM.y + 0.05: a vertical value and a bridge candidate
        public float AngledLoss = float.NaN;  // Lerp(horizontalLoss, verticalLoss, t) when the point lies below the COM
    }

    /// <summary>
    ///     Everything one <c>WearNTear.UpdateSupport</c> pass needs except the neighbours' support: the
    ///     piece's material constants, whether it touches ground, its contacts in the order the game
    ///     visits them, and which pairs of support points stand on opposite sides.
    /// </summary>
    internal sealed class SupportGeometry
    {
        public float MaxSupport, MinSupport, HorizontalLoss, VerticalLoss;
        public bool Grounded;                 // terrain or a non-piece collider: full support
        public readonly List<SupportContact> Contacts = new List<SupportContact>();
        // Flattened (l, m) pairs of Below contact indexes, l < m in visit order, whose support points are
        // at least 100 degrees apart around the COM seen from above (WearNTear.UpdateSupport's bridge test).
        public readonly List<int> Opposite = new List<int>();
    }

    /// <summary>
    ///     The arithmetic of <c>WearNTear.UpdateSupport</c> (no Unity types, so the cascade is testable
    ///     offline) and the removal cascade built on it. The geometry comes from <c>PieceInspect</c>.
    /// </summary>
    internal static class SupportCascade
    {
        public const int Ground = -1;

        // A neighbour whose term reaches the piece's support within this is one it takes support from.
        public const float TieTolerance = 0.01f;

        // A round ends the cascade when no piece fell and no value moved more than this fraction of
        // the piece's max support (1e-5 * 1000 = 0.01 for stone, far above float rounding).
        public const float ConvergenceFraction = 1e-5f;

        // Predict holds a piece at its live value when its own pass over live neighbours differs by more.
        public const float PinTolerance = 0.01f;

        [ThreadStatic] private static List<float> _vertical;

        /// <summary>
        ///     Whether the engine runs a support pass for a piece; when it does not, the piece keeps the
        ///     value it has (no support source, never falls for lack of support).
        /// </summary>
        public static bool RunsSupportPass(bool enabled, bool noSupportWear, bool outsideActiveArea)
        {
            // WearNTearUpdater.UpdateWearNTear: UpdateWear runs only on enabled instances (ItemDrop.Awake
            // disables the WearNTear of an item lying in the world; ItemDrop.MakePiece enables it)
            // WearNTear.UpdateWear: UpdateSupport only with m_noSupportWear; outside the active area it
            // writes max support instead
            return enabled && noSupportWear && !outsideActiveArea;
        }

        /// <summary>
        ///     One pass of <c>WearNTear.UpdateSupport</c>. <paramref name="support" /> is indexed by
        ///     <see cref="SupportContact.Piece" />; NaN marks a neighbour that is gone. Fills
        ///     <paramref name="contactValues" /> (optional, one per contact: the best of the horizontal
        ///     and angled values it hands over, NaN when gone) and the bridge pair that set the result
        ///     (contact indexes, -1 when none).
        /// </summary>
        public static float Pass(SupportGeometry g, IList<float> support, float[] contactValues, out int bridgeL, out int bridgeM)
        {
            bridgeL = bridgeM = -1;
            var vertical = _vertical ?? (_vertical = new List<float>());
            vertical.Clear();
            var best = 0f;
            for (var i = 0; i < g.Contacts.Count; i++)
            {
                var c = g.Contacts[i];
                var s = support[c.Piece];
                if (float.IsNaN(s))
                {
                    vertical.Add(float.NaN);
                    if (contactValues != null) contactValues[i] = float.NaN;
                    continue;
                }
                // As in WearNTear.UpdateSupport: the neighbour's support minus horizontal loss times distance times that support
                var value = s - g.HorizontalLoss * c.Distance * s;
                best = Max(best, value);
                var v = float.NaN;
                if (c.Below)
                {
                    // WearNTear.UpdateSupport: the angled value toward a point below the COM
                    if (!float.IsNaN(c.AngledLoss))
                    {
                        var angled = s - c.AngledLoss * c.Distance * s;
                        best = Max(best, angled);
                        value = Max(value, angled);
                    }
                    // As in WearNTear.UpdateSupport: each support point's value minus vertical loss times distance times that value
                    v = s - g.VerticalLoss * c.Distance * s;
                }
                vertical.Add(v);
                if (contactValues != null) contactValues[i] = value;
            }
            // WearNTear.UpdateSupport: a terrain contact gives max support once the contacts are walked
            if (g.Grounded) return g.MaxSupport;
            // WearNTear.UpdateSupport: two points >= 100 degrees apart carry the average of their vertical values
            for (var k = 0; k + 1 < g.Opposite.Count; k += 2)
            {
                var l = g.Opposite[k];
                var m = g.Opposite[k + 1];
                var vl = vertical[l];
                var vm = vertical[m];
                if (float.IsNaN(vl) || float.IsNaN(vm)) continue;
                var avg = (vl + vm) * 0.5f;
                if (!(avg <= best))
                {
                    best = avg;
                    bridgeL = l;
                    bridgeM = m;
                }
            }
            return Min(best, g.MaxSupport); // Capped at the piece's own max support, as the game does
        }

        /// <summary>
        ///     The neighbours a pass took <paramref name="value" /> from, derived from the same pass (the
        ///     game keeps only the number): <see cref="Ground" /> when grounded, else the bridge pair that set
        ///     it plus every neighbour whose own term reaches it within <see cref="TieTolerance" />.
        /// </summary>
        public static void TakenFrom(SupportGeometry g, float value, float[] contactValues, int bridgeL, int bridgeM, List<int> into)
        {
            into.Clear();
            if (g.Grounded)
            {
                into.Add(Ground);
                return;
            }
            if (!(value > 0f)) return;
            if (bridgeL >= 0)
            {
                AddOnce(into, g.Contacts[bridgeL].Piece);
                AddOnce(into, g.Contacts[bridgeM].Piece);
            }
            for (var i = 0; i < g.Contacts.Count; i++)
            {
                var cv = contactValues[i];
                if (!float.IsNaN(cv) && Min(cv, g.MaxSupport) >= value - TieTolerance) AddOnce(into, g.Contacts[i].Piece);
            }
        }

        private static void AddOnce(List<int> list, int v)
        {
            if (!list.Contains(v)) list.Add(v);
        }

        /// <summary>What a removal cascade found.</summary>
        internal sealed class Result
        {
            public int[] Round;        // 0 stands, -1 removed by the caller, r >= 1 fell at the end of round r
            public float[] FellAt;     // support after the pass that dropped it (NaN unless it fell)
            public float[] Final;      // last value (NaN when removed or fallen)
            public int Rounds;         // rounds run
            public bool Converged;     // false: stopped at maxRounds while values still moved
            public bool[] Pinned;      // Predict only: a simulated piece held at the start value (no geometry, or the pass disagrees)
            public int PinnedCount;    // Predict only: how many simulated pieces not removed are pinned
            public Result Reference;   // Predict only: the same pins with nothing removed
            public bool[] Reached;     // Predict only: a simulated piece the removal changed (see Predict)
        }

        /// <summary>
        ///     The removal cascade over the pieces the rule agrees with. Before it, every piece's own pass
        ///     with its neighbours at their start (live) values is compared with its start value: a piece
        ///     off by more than <see cref="PinTolerance" /> is held by the engine for a reason the rule
        ///     does not model, so it keeps its start value, as a piece with no geometry. With the engine
        ///     settled and the rule exact elsewhere, the start state is a fixed point of every other piece's
        ///     pass, so only the removal moves anything. The first <paramref name="simulated" /> pieces (all
        ///     when negative) are the simulated pool; the rest are neighbours outside it, held at their start
        ///     value with null geometry but not pinned (the caller's truncation covers them). Rule noise under
        ///     the pin tolerance still moves values and can sum along a chain, so a second run with the same
        ///     pins and nothing removed is the reference: a piece is reached when it falls with the removal and
        ///     not in the reference, or ends more than <see cref="PinTolerance" /> from its reference value.
        /// </summary>
        public static Result Predict(IList<SupportGeometry> geometry, IList<float> start, IList<bool> removed,
            IList<bool> canFall, int maxRounds, int simulated = -1)
        {
            var n = start.Count;
            var pool = simulated < 0 ? n : Math.Min(simulated, n);
            var geo = new List<SupportGeometry>(geometry);
            var pinned = new bool[n];
            var pinnedCount = 0;
            for (var i = pool; i < n; i++) geo[i] = null;
            for (var i = 0; i < pool; i++)
            {
                if (removed[i]) continue;
                if (geo[i] != null && Math.Abs(Pass(geo[i], start, null, out _, out _) - start[i]) > PinTolerance) geo[i] = null;
                if (geo[i] != null) continue;
                pinned[i] = true;
                pinnedCount++;
            }
            var res = Run(geo, start, removed, canFall, maxRounds);
            var reference = Run(geo, start, new bool[n], canFall, maxRounds);
            res.Pinned = pinned;
            res.PinnedCount = pinnedCount;
            res.Reference = reference;
            res.Reached = new bool[n];
            for (var i = 0; i < pool; i++)
            {
                if (removed[i] || reference.Round[i] > 0) continue;
                res.Reached[i] = res.Round[i] > 0 || Math.Abs(res.Final[i] - reference.Final[i]) > PinTolerance;
            }
            return res;
        }

        /// <summary>
        ///     Whether piece <paramref name="i" /> of a <see cref="Predict" /> result was reached by the removal
        ///     and lost support for it: it fell, or ended more than <see cref="PinTolerance" /> under its
        ///     reference value.
        /// </summary>
        public static bool Dropped(Result r, int i)
        {
            return r.Reached[i] && (r.Round[i] > 0 || r.Final[i] < r.Reference.Final[i] - PinTolerance);
        }

        /// <summary>
        ///     Whether a <see cref="Predict" /> answer may miss pieces: the cascade did not converge, or it
        ///     reached a piece within <paramref name="margin" /> of the edge of the simulated pieces, which
        ///     may hold pieces past it. <paramref name="distance" /> is each simulated piece's distance to the
        ///     nearest removed one (its length is the number simulated); the edge is
        ///     <paramref name="radius" />, or the farthest simulated piece when the pool was cut to the nearest.
        /// </summary>
        public static bool Truncated(Result r, IList<float> distance, bool cut, float radius, float margin)
        {
            if (!r.Converged) return true;
            var edge = radius;
            if (cut)
            {
                edge = 0f;
                for (var i = 0; i < distance.Count; i++) edge = Max(edge, distance[i]);
            }
            for (var i = 0; i < distance.Count; i++)
                if (distance[i] > edge - margin && Dropped(r, i)) return true;
            return false;
        }

        /// <summary>
        ///     Remove pieces and repeat the support pass until nothing changes. Each round recomputes every
        ///     piece that has geometry from the previous round's values (one sweep, as the game's
        ///     <c>WearNTearUpdater</c> runs <c>UpdateWear</c> on every piece about once a second), then
        ///     every piece that may fall and ends the round under its minimum falls
        ///     (<c>WearNTear.UpdateWear</c>: no support is 100% damage, destroyed in the same call) and is
        ///     gone for the following rounds. A piece with null geometry keeps its start value (the game
        ///     does not recompute it, or it lies outside the simulated area).
        /// </summary>
        public static Result Run(IList<SupportGeometry> geometry, IList<float> start, IList<bool> removed, IList<bool> canFall,
            int maxRounds)
        {
            var n = start.Count;
            var res = new Result { Round = new int[n], FellAt = new float[n], Final = new float[n] };
            var value = new float[n];
            var next = new float[n];
            for (var i = 0; i < n; i++)
            {
                res.FellAt[i] = float.NaN;
                value[i] = start[i];
                if (removed[i])
                {
                    value[i] = float.NaN;
                    res.Round[i] = -1;
                }
            }
            for (var r = 1; r <= maxRounds; r++)
            {
                res.Rounds = r;
                var moved = false;
                for (var i = 0; i < n; i++)
                {
                    var g = geometry[i];
                    if (g == null || float.IsNaN(value[i]))
                    {
                        next[i] = value[i];
                        continue;
                    }
                    next[i] = Pass(g, value, null, out _, out _);
                    if (Math.Abs(next[i] - value[i]) > ConvergenceFraction * g.MaxSupport) moved = true;
                }
                var t = value;
                value = next;
                next = t;
                var fell = false;
                for (var i = 0; i < n; i++)
                {
                    var g = geometry[i];
                    if (g == null || !canFall[i] || float.IsNaN(value[i])) continue;
                    if (value[i] >= g.MinSupport) continue; // WearNTear.HaveSupport: m_support >= GetMinSupport()
                    res.Round[i] = r;
                    res.FellAt[i] = value[i];
                    value[i] = float.NaN;
                    fell = true;
                }
                if (!fell && !moved)
                {
                    res.Converged = true;
                    break;
                }
            }
            Array.Copy(value, res.Final, n);
            return res;
        }

        // Mathf.Max / Mathf.Min as the game calls them.
        private static float Max(float a, float b) => a > b ? a : b;
        private static float Min(float a, float b) => a < b ? a : b;
    }
}
