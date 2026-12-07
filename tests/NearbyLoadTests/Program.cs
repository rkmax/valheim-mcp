using System;
using ValheimMCP;

// Headless checks of src/ValheimMCP/NearbyLoadCore.cs: how far get_nearby sees every object.
// Simulation distance levels as SimulationDistance.GetSimulationDistance gives them:
// 0 = near 1 classic, 1 = near 2, 2 = near 2 classic (the game's original), 3 = near 3.
internal static class Program
{
    private static int _failed;

    private static int Main()
    {
        Run("a workbench 276 m away is past what a 300 m search can see", FarWorkbenchNotLoaded);
        Run("classic near 2 at a zone center loads 160 m, each way", ClassicSquare);
        Run("non-classic near 2 cuts the square's corners", NonClassicCorners);
        Run("a small radius inside the loaded zones comes back whole", SmallRadiusWhole);
        Run("standing off the zone center shortens the near side", OffCenter);
        Console.WriteLine(_failed == 0 ? "All tests passed." : _failed + " test(s) failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("PASS " + name);
        }
        catch (Exception e)
        {
            _failed++;
            Console.WriteLine("FAIL " + name + ": " + e.Message);
        }
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception(what);
    }

    // get_nearby with a 300 m radius answered count 0 while a workbench stood 281 m west of the
    // player: that far, its zone was not loaded.
    private static void FarWorkbenchNotLoaded()
    {
        for (var level = 0; level <= 2; level++)
        {
            int near = level == 0 ? 1 : 2;
            bool classic = level != 1;
            var r = NearbyLoadCore.LoadedRadius(2005f, 3160f, 2005f, 3160f, near, classic, 300f);
            Check(r < 281f, "level " + level + " loadedRadius " + r + " should be under 281");
            Check(r > 0f, "level " + level + " loadedRadius " + r + " should be positive");
        }
    }

    private static void ClassicSquare()
    {
        var r = NearbyLoadCore.LoadedRadius(0f, 0f, 0f, 0f, 2, true, 300f);
        Check(Math.Abs(r - 160f) < 0.01f, "loadedRadius " + r + ", want 160");
    }

    private static void NonClassicCorners()
    {
        var classic = NearbyLoadCore.LoadedRadius(0f, 0f, 0f, 0f, 2, true, 300f);
        var round = NearbyLoadCore.LoadedRadius(0f, 0f, 0f, 0f, 2, false, 300f);
        Check(round < classic, "non-classic " + round + " should be under classic " + classic);
        // Zone (2, 2) has its center 181 m away, past 160: not loaded; (2, 1) at 143 m is.
        Check(!NearbyLoadCore.NearZoneLoaded(0, 0, 2, 2, 2, false), "corner zone (2,2) loaded");
        Check(NearbyLoadCore.NearZoneLoaded(0, 0, 2, 1, 2, false), "zone (2,1) not loaded");
        Check(NearbyLoadCore.NearZoneLoaded(0, 0, 2, 2, 2, true), "classic corner zone not loaded");
    }

    private static void SmallRadiusWhole()
    {
        var r = NearbyLoadCore.LoadedRadius(10f, -5f, 10f, -5f, 2, true, 30f);
        Check(r == 30f, "loadedRadius " + r + ", want the 30 asked");
    }

    private static void OffCenter()
    {
        // 31 m east of the center of zone 0: the east edge of the 5x5 square is 160 - 31 away.
        var r = NearbyLoadCore.LoadedRadius(31f, 0f, 31f, 0f, 2, true, 300f);
        Check(Math.Abs(r - 129f) < 0.01f, "loadedRadius " + r + ", want 129");
        Check(NearbyLoadCore.ZoneOf(31.9f) == 0 && NearbyLoadCore.ZoneOf(32f) == 1, "zone boundary");
    }
}
