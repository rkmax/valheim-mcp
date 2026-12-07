using System;
using System.Collections.Generic;

namespace ValheimMCP.Tests
{
    internal static class Program
    {
        private static int _failed;

        private static int Main()
        {
            BeamFallsThenWhatRestsOnIt();
            BeamHangsFromWhatRestsOnIt();
            HeldFromTwoSidesStays();
            BridgeLosesASideAndFalls();
            GroundedPieceNeverFalls();
            TakenFromNamesTheSupports();
            FallThresholdIsTheMinimum();
            SideDistanceDecidesTheValue();
            BridgeAveragesUnequalSupports();
            PieceTheEngineHoldsDoesNotFall();
            SameCallSameAnswer();
            NoPassForDisabledPiece();
            KeystoneOnAHeldPieceStillFalls();
            SinkingPairIsPinned();
            BridgeOnASinkingPairFalls();
            NoRemovalListsNothing();
            NoiseUnderThePinToleranceIsNotReached();
            CutPoolTruncatesOnlyWhereTheCascadeReachesItsEdge();
            NeighboursOutsideThePoolAreNotPinned();
            ChainedNoiseIsNotReached();
            FallInTheReferenceIsNotListed();
            Console.WriteLine(_failed == 0 ? "all checks passed" : _failed + " check(s) failed");
            return _failed == 0 ? 0 : 1;
        }

        // WearNTear.GetMaterialProperties: Wood 100/10, h 0.2, v 0.125; Stone 1000/100, h 1, v 0.125.
        private static SupportGeometry Wood(bool grounded = false) =>
            new SupportGeometry { MaxSupport = 100f, MinSupport = 10f, HorizontalLoss = 0.2f, VerticalLoss = 0.125f, Grounded = grounded };

        private static SupportGeometry Stone(bool grounded = false) =>
            new SupportGeometry { MaxSupport = 1000f, MinSupport = 100f, HorizontalLoss = 1f, VerticalLoss = 0.125f, Grounded = grounded };

        // A neighbour straight below the COM: t = 1, so the angled loss is the vertical loss.
        private static void Below(SupportGeometry g, int piece, float d, float angledLoss = float.NaN)
        {
            g.Contacts.Add(new SupportContact
                { Piece = piece, Distance = d, Below = true, AngledLoss = float.IsNaN(angledLoss) ? g.VerticalLoss : angledLoss });
        }

        // A neighbour whose support point is above the COM: only the horizontal value.
        private static void Side(SupportGeometry g, int piece, float d)
        {
            g.Contacts.Add(new SupportContact { Piece = piece, Distance = d });
        }

        private static void Opposite(SupportGeometry g, int l, int m)
        {
            g.Opposite.Add(l);
            g.Opposite.Add(m);
        }

        // The values the game settles on after loading: every piece starts at max support (WearNTear.Awake).
        private static float[] Settle(List<SupportGeometry> geo)
        {
            var n = geo.Count;
            var start = new float[n];
            for (var i = 0; i < n; i++) start[i] = geo[i].MaxSupport;
            var res = SupportCascade.Run(geo, start, new bool[n], All(n), 1000);
            Check(res.Converged, "settling converged");
            for (var i = 0; i < n; i++) Check(res.Round[i] == 0, "piece " + i + " stands before the removal");
            return res.Final;
        }

        private static SupportCascade.Result Remove(List<SupportGeometry> geo, float[] start, params int[] ids)
        {
            var removed = new bool[geo.Count];
            foreach (var i in ids) removed[i] = true;
            var res = SupportCascade.Run(geo, start, removed, All(geo.Count), 1000);
            Check(res.Converged, "cascade converged");
            return res;
        }

        private static bool[] All(int n)
        {
            var a = new bool[n];
            for (var i = 0; i < n; i++) a[i] = true;
            return a;
        }

        // A column on ground, a beam on it, and a load on the beam that gives the beam nothing back
        // (it does not support, or it is too far): the beam falls in round 1, the load in round 2.
        private static void BeamFallsThenWhatRestsOnIt()
        {
            Console.WriteLine("cascade: column, beam, load");
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);
            var load = Wood();
            Below(load, 1, 1f);
            var geo = new List<SupportGeometry> { column, beam, load };
            var start = Settle(geo);
            Near(start[1], 86.25f, "beam settles at 100 - 0.125 * 1.1 * 100");
            var res = Remove(geo, start, 0);
            Check(res.Round[0] == -1, "column is the removed piece");
            Check(res.Round[1] == 1, "beam falls in round 1 (got " + res.Round[1] + ")");
            Check(res.Round[2] == 2, "load falls in round 2 (got " + res.Round[2] + ")");
            Check(res.FellAt[1] < 10f, "beam fell under its minimum");
        }

        // The same, but the load supports and touches the beam: the beam takes a horizontal value from
        // it, so the two hold each other and sink together for several rounds before both fall.
        private static void BeamHangsFromWhatRestsOnIt()
        {
            Console.WriteLine("cascade: beam hangs from its load");
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);
            Side(beam, 2, 1f);
            var load = Wood();
            Below(load, 1, 1f);
            var geo = new List<SupportGeometry> { column, beam, load };
            var res = Remove(geo, Settle(geo), 0);
            Check(res.Round[1] > 1, "beam does not fall in round 1 (got " + res.Round[1] + ")");
            Check(res.Round[1] > 0 && res.Round[2] > 0, "beam and load both fall");
            Check(Math.Abs(res.Round[1] - res.Round[2]) == 1, "the second falls the round after the first");
        }

        // A beam between two columns on ground: removing one leaves the other's value.
        private static void HeldFromTwoSidesStays()
        {
            Console.WriteLine("cascade: held from two sides");
            var left = Wood(true);
            var right = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);
            Below(beam, 1, 1.1f);
            Opposite(beam, 0, 1);
            var geo = new List<SupportGeometry> { left, right, beam };
            var res = Remove(geo, Settle(geo), 0);
            Check(res.Round[2] == 0, "beam stands");
            Near(res.Final[2], 86.25f, "beam keeps the right column's value");
            Check(res.Round[1] == 0 && res.Final[1] == 100f, "right column untouched");
        }

        // A stone keystone whose sideways contacts give nothing alone (stone loses all support in 1 m
        // horizontally) and that stands only on the average of two opposite vertical values.
        private static void BridgeLosesASideAndFalls()
        {
            Console.WriteLine("cascade: bridge rule");
            var a = Stone(true);
            var b = Stone(true);
            var key = Stone();
            Below(key, 0, 1.5f, 0.95f);
            Below(key, 1, 1.5f, 0.95f);
            Opposite(key, 0, 1);
            var geo = new List<SupportGeometry> { a, b, key };
            var start = Settle(geo);
            Near(start[2], 812.5f, "keystone stands on the bridge average 1000 - 0.125 * 1.5 * 1000");
            var res = Remove(geo, start, 0);
            Check(res.Round[2] == 1, "keystone falls in round 1 when one side goes (got " + res.Round[2] + ")");
        }

        // A piece touching ground keeps max support whatever around it is removed.
        private static void GroundedPieceNeverFalls()
        {
            Console.WriteLine("cascade: grounded piece");
            var floor = Wood(true);
            Side(floor, 1, 0.5f);
            Side(floor, 2, 0.5f);
            var wallA = Wood();
            Below(wallA, 0, 1f);
            var wallB = Wood();
            Below(wallB, 0, 1f);
            var geo = new List<SupportGeometry> { floor, wallA, wallB };
            var res = Remove(geo, Settle(geo), 1, 2);
            Check(res.Round[0] == 0, "floor stands");
            Check(res.Final[0] == 100f, "floor keeps max support");
        }

        private static void TakenFromNamesTheSupports()
        {
            Console.WriteLine("supportedBy: derived from the pass");
            var into = new List<int>();

            var ground = Wood(true);
            Side(ground, 0, 1f);
            var cv = new float[1];
            var v = SupportCascade.Pass(ground, new[] { 50f }, cv, out var bl, out var bm);
            SupportCascade.TakenFrom(ground, v, cv, bl, bm, into);
            Check(into.Count == 1 && into[0] == SupportCascade.Ground, "grounded piece names the ground only");

            var beam = Wood();
            Below(beam, 0, 1.1f);
            Below(beam, 1, 1.1f);
            Side(beam, 2, 1f);
            cv = new float[3];
            v = SupportCascade.Pass(beam, new[] { 100f, 100f, 80f }, cv, out bl, out bm);
            SupportCascade.TakenFrom(beam, v, cv, bl, bm, into);
            Check(into.Count == 2 && into.Contains(0) && into.Contains(1), "beam on two equal columns names both, not its load");

            var key = Stone();
            Below(key, 0, 1.5f, 0.95f);
            Below(key, 1, 1.5f, 0.95f);
            Opposite(key, 0, 1);
            cv = new float[2];
            v = SupportCascade.Pass(key, new[] { 1000f, 1000f }, cv, out bl, out bm);
            SupportCascade.TakenFrom(key, v, cv, bl, bm, into);
            Check(bl == 0 && bm == 1 && into.Count == 2, "a bridge names its pair");

            var loose = Wood();
            Side(loose, 0, 1f);
            cv = new float[1];
            v = SupportCascade.Pass(loose, new[] { float.NaN }, cv, out bl, out bm);
            SupportCascade.TakenFrom(loose, v, cv, bl, bm, into);
            Check(v == 0f && into.Count == 0, "a piece whose only neighbour is gone names nothing");
        }

        // A piece on a near column and a far one: with the near column removed it keeps the far
        // column's horizontal value, 100 - 0.2 * d * 100. Just above the minimum (10) it stays, just
        // below it falls (WearNTear.HaveSupport: m_support >= GetMinSupport()).
        private static void FallThresholdIsTheMinimum()
        {
            Console.WriteLine("cascade: fall threshold");
            foreach (var (d, value, stays) in new[] { (4.4975f, 10.05f, true), (4.5025f, 9.95f, false) })
            {
                var near = Wood(true);
                var far = Wood(true);
                var piece = Wood();
                Below(piece, 0, 1f);
                Side(piece, 1, d);
                var geo = new List<SupportGeometry> { near, far, piece };
                var res = Remove(geo, Settle(geo), 0);
                if (stays)
                {
                    Check(res.Round[2] == 0, "piece at " + value + " stays (fell in round " + res.Round[2] + ")");
                    Near(res.Final[2], value, "piece keeps the far column's value");
                }
                else
                {
                    Check(res.Round[2] == 1, "piece at " + value + " falls in round 1 (got " + res.Round[2] + ")");
                    Near(res.FellAt[2], value, "piece fell at the far column's value");
                }
            }
        }

        // A side contact 0.5 m away gives 100 - 0.2 * 0.5 * 100 = 90, above the column under it
        // (100 - 0.125 * 1.1 * 100 = 86.25): the distance decides which one sets the value.
        private static void SideDistanceDecidesTheValue()
        {
            Console.WriteLine("pass: side contact distance");
            var piece = Wood();
            Below(piece, 0, 1.1f);
            Side(piece, 1, 0.5f);
            var cv = new float[2];
            var v = SupportCascade.Pass(piece, new[] { 100f, 100f }, cv, out _, out _);
            Near(v, 90f, "the side contact at 0.5 m sets the support");
            Near(cv[1], 90f, "the side contact hands over 90");
        }

        // Opposite vertical values 812.5 (1000) and 487.5 (600) carry their average, 650.
        private static void BridgeAveragesUnequalSupports()
        {
            Console.WriteLine("pass: bridge with unequal supports");
            var key = Stone();
            Below(key, 0, 1.5f, 0.95f);
            Below(key, 1, 1.5f, 0.95f);
            Opposite(key, 0, 1);
            var v = SupportCascade.Pass(key, new[] { 1000f, 600f }, new float[2], out var bl, out var bm);
            Near(v, 650f, "bridge takes the average of 812.5 and 487.5");
            Check(bl == 0 && bm == 1, "the pair sets it");
        }

        // Live: a Vineberry at support 100 whose fresh pass finds nothing listed as falling whatever was
        // removed. A piece the pass drops with nothing removed is held by the engine for a reason the
        // rule does not model: removing an unrelated piece must not list it, nor what rests on it, nor
        // count it as reached by the removal, while a real dependent of the removed piece still falls.
        private static void PieceTheEngineHoldsDoesNotFall()
        {
            Console.WriteLine("predict: a piece the engine holds without a modelled neighbour");
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);
            var held = Wood();        // no contacts: the fresh pass gives 0, the engine reads 100
            var onHeld = Wood();
            Below(onHeld, 2, 1f);
            var geo = new List<SupportGeometry> { column, beam, held, onHeld };
            var start = new[] { 100f, 86.25f, 100f, 87.5f };
            var removed = new bool[4];
            removed[0] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(4), 1000);
            Check(res.Round[2] == 0 && res.Round[3] == 0, "held piece and what rests on it stand (rounds " + res.Round[2] + ", " + res.Round[3] + ")");
            Check(!SupportCascade.Dropped(res, 2) && !SupportCascade.Dropped(res, 3), "the removal does not reach them");
            Check(res.Round[1] == 1, "the beam on the removed column still falls (got " + res.Round[1] + ")");
            Check(res.Converged, "cascade converged, so nothing marks it truncated");
            Check(res.PinnedCount == 1 && res.Pinned[2], "only the held piece is pinned (got " + res.PinnedCount + ")");

            var none = SupportCascade.Predict(geo, start, new bool[4], All(4), 1000);
            var reached = 0;
            for (var i = 0; i < 4; i++) if (SupportCascade.Dropped(none, i)) reached++;
            Check(reached == 0 && none.Converged, "removing nothing drops nothing (got " + reached + ")");
        }

        private static void SameCallSameAnswer()
        {
            Console.WriteLine("predict: same input, same answer");
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);
            Side(beam, 3, 1f);
            var held = Wood();
            var load = Wood();
            Below(load, 1, 1f);
            Below(load, 2, 1f);
            var geo = new List<SupportGeometry> { column, beam, held, load };
            var start = new[] { 100f, 86.25f, 100f, 87.5f };
            var removed = new bool[4];
            removed[0] = true;
            var a = SupportCascade.Predict(geo, start, removed, All(4), 1000);
            var b = SupportCascade.Predict(geo, start, removed, All(4), 1000);
            var same = a.Rounds == b.Rounds && a.Converged == b.Converged;
            for (var i = 0; i < 4; i++)
                same &= a.Round[i] == b.Round[i] && a.Final[i].Equals(b.Final[i]) && a.FellAt[i].Equals(b.FellAt[i]);
            Check(same, "two identical calls give the same rounds and values");
            Check(geo[2] != null, "the prediction leaves the caller's geometry as it was");
        }

        // A stone keystone bridges P (no contacts, the engine holds it at 1000) and a grounded column R.
        // P's own pass gives 0, so P is pinned; the keystone's pass gives its live value, so it follows
        // the rule and falls when removing R takes its bridge.
        private static void KeystoneOnAHeldPieceStillFalls()
        {
            Console.WriteLine("predict: keystone on a pinned piece");
            var p = Stone();
            var r = Stone(true);
            var key = Stone();
            Below(key, 0, 1.5f, 0.95f);
            Below(key, 1, 1.5f, 0.95f);
            Opposite(key, 0, 1);
            var geo = new List<SupportGeometry> { p, r, key };
            var start = new[] { 1000f, 1000f, 812.5f };
            var removed = new bool[3];
            removed[1] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(3), 1000);
            Check(res.Round[2] == 1, "keystone falls in round 1 when R goes (got " + res.Round[2] + ")");
            Check(res.Pinned[0] && !res.Pinned[2] && res.PinnedCount == 1, "only P is pinned (got " + res.PinnedCount + ")");
            Check(res.Round[0] == 0, "P stands");
        }

        // Two pieces that hold only each other would sink together and fall in round 11 with nothing
        // removed: each pass gives 80 against a live 100, so both are pinned with P. Removing an
        // unrelated column lists only the beam on it.
        private static void SinkingPairIsPinned()
        {
            Console.WriteLine("predict: sinking pair");
            var p = Wood();
            var a = Wood();
            Side(a, 2, 1f);
            var b = Wood();
            Side(b, 1, 1f);
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 3, 1.1f);
            var geo = new List<SupportGeometry> { p, a, b, column, beam };
            var start = new[] { 100f, 100f, 100f, 100f, 86.25f };
            var removed = new bool[5];
            removed[3] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(5), 1000);
            Check(res.Round[0] == 0 && res.Round[1] == 0 && res.Round[2] == 0, "P and the pair are not listed (rounds " +
                                                                               res.Round[0] + ", " + res.Round[1] + ", " + res.Round[2] + ")");
            Check(res.PinnedCount == 3, "P and the pair pinned (got " + res.PinnedCount + ")");
            Check(res.Round[4] == 1, "the beam on the removed column falls (got " + res.Round[4] + ")");
        }

        // K (max 100, min 50, h 0.6) bridges A of a sinking pair (d 1, angled 0.95) and a grounded R
        // (d 4): (87.5 + 50) / 2 = 68.75, its live value. A and B are pinned at 100, K follows the rule:
        // removing R leaves max(40, 5) = 40 under 50, so K falls in round 1.
        private static List<SupportGeometry> SinkingPairAndBridge(out float[] start)
        {
            var a = Wood();
            Side(a, 1, 1f);
            var b = Wood();
            Side(b, 0, 1f);
            var r = Wood(true);
            var k = new SupportGeometry { MaxSupport = 100f, MinSupport = 50f, HorizontalLoss = 0.6f, VerticalLoss = 0.125f };
            Below(k, 0, 1f, 0.95f);
            Below(k, 2, 4f, 0.95f);
            Opposite(k, 0, 1);
            start = new[] { 100f, 100f, 100f, 68.75f };
            return new List<SupportGeometry> { a, b, r, k };
        }

        private static void BridgeOnASinkingPairFalls()
        {
            Console.WriteLine("predict: bridge on a sinking pair");
            var geo = SinkingPairAndBridge(out var start);
            var removed = new bool[4];
            removed[2] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(4), 1000);
            Check(res.Round[3] == 1, "K falls in round 1 when R goes (got " + res.Round[3] + ")");
            Check(res.Pinned[0] && res.Pinned[1] && !res.Pinned[3], "A and B pinned, K follows the rule");
            Check(res.Round[0] == 0 && res.Round[1] == 0, "A and B stand");
        }

        // With nothing removed nothing is listed or reached, though A and B sink under the rule and X,
        // live 15, gets only 100 - 0.2 * 4.55 * 100 = 9 from its one side contact (off by 6).
        private static void NoRemovalListsNothing()
        {
            Console.WriteLine("predict: nothing removed");
            var geo = SinkingPairAndBridge(out var s4);
            var x = Wood();
            Side(x, 2, 4.55f);
            geo.Add(x);
            var start = new[] { s4[0], s4[1], s4[2], s4[3], 15f };
            var res = SupportCascade.Predict(geo, start, new bool[5], All(5), 1000);
            var listed = 0;
            var reached = 0;
            for (var i = 0; i < 5; i++)
            {
                if (res.Round[i] > 0) listed++;
                if (SupportCascade.Dropped(res, i)) reached++;
            }
            Check(listed == 0 && reached == 0 && res.Converged, "nothing listed or reached (listed " + listed + ", reached " + reached + ")");
            Check(res.PinnedCount == 3, "A, B and X pinned (got " + res.PinnedCount + ")");
        }

        // Live values carry noise the pin check accepts: inspect_pieces read wood_floor 38.837 where its
        // pass gives 38.833 (a live base). A floor a removal never touches, read 0.005 above its
        // pass, sinks to the pass in round 1; that is not the removal reaching it, so at the edge of the
        // simulated pieces it must not mark the answer truncated.
        private static void NoiseUnderThePinToleranceIsNotReached()
        {
            Console.WriteLine("predict: live noise under the pin tolerance");
            var column = Wood(true);
            var floor = Wood();
            Below(floor, 0, 1f);      // 100 - 0.125 * 1 * 100 = 87.5
            var other = Wood(true);   // the removed piece, not a neighbour of the floor
            var geo = new List<SupportGeometry> { column, floor, other };
            var start = new[] { 100f, 87.505f, 100f };
            var removed = new bool[3];
            removed[2] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(3), 1000);
            Check(!res.Pinned[1], "the floor is within the pin tolerance, so it follows the rule");
            Check(!SupportCascade.Dropped(res, 1), "noise the pin check accepts is not a drop (final " + res.Final[1] + ")");
            Check(!SupportCascade.Truncated(res, new[] { 0f, 39f, 0f }, true, 40f, 8f),
                "a floor at the edge that only sheds noise does not truncate the answer");
        }

        // The pool is cut to the nearest pieces in a dense base (2428 within 40 m of one wall in a live world,
        // over the 2000 cap): the cut alone cuts no row. The answer is truncated only when the cascade
        // reaches the edge of the pieces actually simulated, or does not converge.
        private static void CutPoolTruncatesOnlyWhereTheCascadeReachesItsEdge()
        {
            Console.WriteLine("predict: truncated at the edge of the simulated pieces");
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);     // falls when the column goes
            var far = Wood(true);
            var geo = new List<SupportGeometry> { column, beam, far };
            var start = new[] { 100f, 86.25f, 100f };
            var removed = new bool[3];
            removed[0] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(3), 1000);
            Check(res.Round[1] == 1, "the beam falls (got " + res.Round[1] + ")");
            // kept pieces end at 30 m: the edge is 30 m, not the 40 m radius
            Check(!SupportCascade.Truncated(res, new[] { 0f, 1f, 30f }, true, 40f, 8f),
                "a fall next to the removed piece in a cut pool is the whole answer");
            Check(SupportCascade.Truncated(res, new[] { 0f, 25f, 30f }, true, 40f, 8f),
                "a fall within the margin of the last kept piece may hold pieces past the cut");
            Check(!SupportCascade.Truncated(res, new[] { 0f, 25f, 30f }, false, 40f, 8f),
                "without a cut the edge is the radius");
            var stopped = SupportCascade.Predict(geo, start, removed, All(3), 0);
            Check(SupportCascade.Truncated(stopped, new[] { 0f, 1f, 30f }, false, 40f, 8f),
                "a cascade that did not converge is truncated");
        }

        // C7: pinned counts simulated pieces held at their live value. A neighbour outside the pool (past
        // 40 m, or past the 2000 nearest) keeps its live value with null geometry but is not counted:
        // in a live base such neighbours were most of `pinned` (about 25 of 26 around one stair).
        private static void NeighboursOutsideThePoolAreNotPinned()
        {
            Console.WriteLine("predict: neighbours outside the pool");
            var column = Wood(true);
            var beam = Wood();
            Below(beam, 0, 1.1f);
            Side(beam, 3, 1f);        // index 3: a neighbour outside the pool
            var held = Wood();        // simulated, no contacts: the pass gives 0, live 100
            var geo = new List<SupportGeometry> { column, beam, held, null };
            var start = new[] { 100f, 86.25f, 100f, 50f };
            var removed = new bool[4];
            removed[0] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(4), 1000, 3);
            Check(res.PinnedCount == 1 && res.Pinned[2] && !res.Pinned[3], "only the simulated held piece is pinned (got " + res.PinnedCount + ")");
            Check(res.Final[3] == 50f, "the outside neighbour keeps its live value");
            Check(res.Round[1] == 0 && Math.Abs(res.Final[1] - 40f) < 0.01f,
                "the outside neighbour still holds the beam at 50 - 0.2 * 1 * 50 = 40 (got round " + res.Round[1] + ", " + res.Final[1] + ")");
        }

        // Noise under the pin tolerance sums along a chain: six stacked floors, each read 0.008 above its
        // pass over live neighbours, sink 0.008, 0.0155, 0.0225... below their live values with nothing
        // touching them. Against live values the top ones would read as reached; against the reference
        // run with the same pins they are not, so an unrelated removal lists nothing and truncates nothing.
        private static void ChainedNoiseIsNotReached()
        {
            Console.WriteLine("predict: noise summed along a chain");
            const int floors = 6;
            var geo = new List<SupportGeometry> { Wood(true) };
            for (var k = 1; k <= floors; k++)
            {
                var f = Wood();
                Below(f, k - 1, 0.5f);
                geo.Add(f);
            }
            geo.Add(Wood(true)); // the removed piece, touching none of them
            var n = geo.Count;
            var start = new float[n];
            start[0] = 100f;
            for (var k = 1; k <= floors; k++) start[k] = SupportCascade.Pass(geo[k], start, null, out _, out _) + 0.008f;
            start[n - 1] = 100f;
            var removed = new bool[n];
            removed[n - 1] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(n), 1000);
            var pinnedFloors = 0;
            var listed = 0;
            var reached = 0;
            for (var k = 1; k <= floors; k++)
            {
                if (res.Pinned[k]) pinnedFloors++;
                if (res.Round[k] > 0 && res.Reached[k]) listed++;
                if (SupportCascade.Dropped(res, k)) reached++;
            }
            Check(pinnedFloors == 0, "every floor is within the pin tolerance (pinned " + pinnedFloors + ")");
            Check(start[floors] - res.Final[floors] > 0.01f, "the top floor sinks more than 0.01 under its live value (" + (start[floors] - res.Final[floors]) + ")");
            Check(listed == 0 && reached == 0, "nothing listed or reached (listed " + listed + ", reached " + reached + ")");
            var distance = new float[n];
            for (var k = 0; k < n; k++) distance[k] = 35f;
            distance[n - 1] = 0f;
            Check(!SupportCascade.Truncated(res, distance, false, 40f, 8f), "floors in the 32-40 m band do not truncate the answer");
        }

        // A piece within the pin tolerance whose pass is under its minimum falls whether or not anything
        // is removed: 100 - 0.2 * 4.50025 * 100 = 9.995 against a minimum of 10, read live at 10.004. It falls
        // in the reference too, so an unrelated removal does not list it.
        private static void FallInTheReferenceIsNotListed()
        {
            Console.WriteLine("predict: a fall the reference has too");
            var column = Wood(true);
            var ledge = Wood();
            Side(ledge, 0, 4.50025f);
            var other = Wood(true);
            var geo = new List<SupportGeometry> { column, ledge, other };
            var start = new[] { 100f, 10.004f, 100f };
            var removed = new bool[3];
            removed[2] = true;
            var res = SupportCascade.Predict(geo, start, removed, All(3), 1000);
            Check(!res.Pinned[1], "the ledge follows the rule");
            Check(res.Round[1] == 1 && res.Reference.Round[1] == 1, "it falls in both runs (rounds " + res.Round[1] + ", " + res.Reference.Round[1] + ")");
            Check(!res.Reached[1] && !SupportCascade.Dropped(res, 1), "the removal did not reach it, so it is not listed");
        }

        private static void NoPassForDisabledPiece()
        {
            Console.WriteLine("engine gate: support pass");
            Check(SupportCascade.RunsSupportPass(true, true, false), "an enabled piece in the active area gets a pass");
            Check(!SupportCascade.RunsSupportPass(false, true, false), "a disabled WearNTear (item lying in the world) gets none");
            Check(!SupportCascade.RunsSupportPass(true, false, false), "noSupportWear false gets none");
            Check(!SupportCascade.RunsSupportPass(true, true, true), "outside the active area gets none");
        }

        private static void Near(float actual, float expected, string what)
        {
            Check(Math.Abs(actual - expected) < 0.01f, what + " (got " + actual + ", expected " + expected + ")");
        }

        private static void Check(bool ok, string what)
        {
            if (ok) return;
            _failed++;
            Console.WriteLine("  FAIL " + what);
        }
    }
}
