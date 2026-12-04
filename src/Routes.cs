using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VNHook
{
    /// <summary>One automation run through the game: the option picked at each choice, in order.</summary>
    public sealed class RouteRun
    {
        public readonly List<int[]> Picks = new List<int[]>();   // {option (1-based), how many options there were}
        public bool Finished;                                     // reached the end (not stopped half-way)
        public string Date = "";

        public string Describe() => Picks.Count == 0 ? "no choices" : string.Join(" → ", Picks.Select(p => p[0].ToString(CultureInfo.InvariantCulture)));

        public string PicksText() => string.Join(",", Picks.Select(p => p[0] + "/" + p[1]));

        public static RouteRun Parse(string picks, bool finished, string date)
        {
            var r = new RouteRun { Finished = finished, Date = date ?? "" };
            foreach (var part in (picks ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var ab = part.Split('/');
                int o, n;
                if (ab.Length == 2 && int.TryParse(ab[0], out o) && int.TryParse(ab[1], out n) && o >= 1 && n >= o) r.Picks.Add(new[] { o, n });
            }
            return r;
        }
    }

    /// <summary>
    /// Picks options so that runs cover every route: at each choice an option no run has taken yet comes first
    /// (lowest number first), then options whose branch isn't fully explored, least-travelled first. A branch counts as
    /// explored once runs reached the end through every option below it. Example: 1,3,1 then 2,… then 3,… and so on.
    /// </summary>
    public static class RoutePlanner
    {
        public static int Choose(IList<RouteRun> runs, IList<int[]> prefix, int optionCount)
        {
            if (optionCount < 2) return 1;
            string p = Key(prefix, prefix.Count);
            var through = new int[optionCount + 1];
            foreach (var r in runs)
            {
                if (r.Picks.Count <= prefix.Count || Key(r.Picks, prefix.Count) != p) continue;
                int o = r.Picks[prefix.Count][0];
                if (o >= 1 && o <= optionCount) through[o]++;
            }
            for (int o = 1; o <= optionCount; o++) if (through[o] == 0) return o;   // never taken yet
            int best = -1;
            for (int o = 1; o <= optionCount; o++)
            {
                var child = prefix.Concat(new[] { new[] { o, optionCount } }).ToList();
                if (Done(runs, child)) continue;
                if (best < 0 || through[o] < through[best]) best = o;
            }
            return best > 0 ? best : 1;
        }

        /// <summary>True when every route below these picks has been played to the end.</summary>
        public static bool Done(IList<RouteRun> runs, IList<int[]> prefix)
        {
            string p = Key(prefix, prefix.Count);
            int n = 0;
            foreach (var r in runs)
            {
                if (r.Picks.Count < prefix.Count || Key(r.Picks, prefix.Count) != p) continue;
                if (r.Picks.Count == prefix.Count && r.Finished) return true;          // a run ended right here
                if (r.Picks.Count > prefix.Count) n = Math.Max(n, r.Picks[prefix.Count][1]);
            }
            if (n < 2) return false;
            for (int o = 1; o <= n; o++)
                if (!Done(runs, prefix.Concat(new[] { new[] { o, n } }).ToList())) return false;
            return true;
        }

        static string Key(IList<int[]> picks, int count)
        {
            var parts = new string[count];
            for (int i = 0; i < count; i++) parts[i] = picks[i][0].ToString(CultureInfo.InvariantCulture);
            return string.Join(",", parts);
        }
    }
}
