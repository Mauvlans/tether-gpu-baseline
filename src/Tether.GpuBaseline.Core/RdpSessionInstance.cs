namespace Tether.GpuBaseline.Core;

using System.Text.RegularExpressions;

/// <summary>
/// RemoteFX counters exist once per RDP session (including disconnected/other sessions).
/// Samples are captured per instance as "(session#NAME)"; this keeps only the active session and renames it to "(session)".
/// Summing instances (the old behaviour) added a stale session's 66 ms encode time to the live 15 ms, giving false 81 ms warnings.
/// </summary>
public static class RdpSessionInstance
{
    static readonly Regex Inst = new(@"^\\(RemoteFX [^(]+)\(session#(.*)\)\\(.*)$");

    public static List<Sample> SelectActive(IEnumerable<Sample> samples, int sessionId)
    {
        var list = samples.ToList();
        var parsed = list.Select(s => (s, m: Inst.Match(s.Counter))).ToList();
        var gfx = parsed.Where(x => x.m.Success && x.m.Groups[1].Value == "RemoteFX Graphics").ToList();
        var net = parsed.Where(x => x.m.Success && x.m.Groups[1].Value == "RemoteFX Network").ToList();

        string? Choose(List<(Sample s, Match m)> rows, string activityCounter)
        {
            var names = rows.Select(r => r.m.Groups[2].Value).Distinct().ToList();
            if (names.Count <= 1) return names.FirstOrDefault();
            return names.OrderByDescending(n => rows.Where(r => r.m.Groups[2].Value == n && r.m.Groups[3].Value.Contains(activityCounter)).Sum(r => r.s.Value))
                        .ThenByDescending(n => EndsWithId(n, sessionId))
                        .First();
        }
        // Only the connected session has RemoteFX Network counters, so a single network instance identifies the live session.
        var netNames = net.Select(r => r.m.Groups[2].Value).Distinct().ToList();
        string? n = netNames.Count == 1 ? netNames[0] : Choose(net, "Current UDP Bandwidth");
        var gfxNames = gfx.Select(r => r.m.Groups[2].Value).Distinct().ToList();
        // A graphics instance that actually sent frames wins; the network match is only a tie-breaker when all are idle.
        string? busiest = Choose(gfx, "Output Frames/Second");
        bool busiestSent = busiest is not null && gfx.Any(r => r.m.Groups[2].Value == busiest && r.m.Groups[3].Value.Contains("Output Frames/Second") && r.s.Value > 0);
        string? g = busiestSent ? busiest : (n is not null && gfxNames.Contains(n) ? n : busiest);

        var outp = new List<Sample>();
        foreach (var (s, m) in parsed)
        {
            if (!m.Success) { outp.Add(s); continue; }
            string want = m.Groups[1].Value == "RemoteFX Graphics" ? g! : n!;
            if (m.Groups[2].Value == want) outp.Add(s with { Counter = $@"\{m.Groups[1].Value}(session)\{m.Groups[3].Value}" });
        }
        return outp;
    }

    static bool EndsWithId(string name, int id) => Regex.Match(name, @"(\d+)\s*$") is { Success: true } m && m.Groups[1].Value == id.ToString();
}
