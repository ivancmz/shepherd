using System.Text.Json;
using Shepherd.Protocol;

namespace Shepherd.Mcp;

/// <summary>
/// Finds the herdr pane a Codex session runs in, and the thread herdr knows for it (ADR-0014).
/// The match is by process: a pane is ours if one of its foreground processes is an ancestor of
/// this shim (codex.exe → node.exe). Never by folder: two Codex can share one.
/// </summary>
public static class HerdrPanes
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public sealed record Match(string PaneId, string? ThreadId);

    /// <summary>The lookup for this shim, or null where it does not apply (not Windows, no herdr).</summary>
    public static Func<CancellationToken, Task<Match?>>? ForThisProcess()
    {
        if (!OperatingSystem.IsWindows() || ToolPaths.Herdr() is not { } herdr) return null;
        var runner = BrokerRunners.Process();
        HashSet<int>? ancestors = null;
        return ct => FindAsync(runner, herdr, ancestors ??= Ancestors(Environment.ProcessId), ct);
    }

    /// <summary>
    /// The pane among <c>herdr pane list</c>'s Codex panes whose foreground process is one of
    /// <paramref name="ancestors"/>, with its <c>agent_session</c> if herdr has one; null if none matches.
    /// </summary>
    public static async Task<Match?> FindAsync(ICommandRunner runner, string herdr, IReadOnlySet<int> ancestors, CancellationToken ct)
    {
        var list = await runner.RunAsync(herdr, ["pane", "list"], Timeout, ct).ConfigureAwait(false);
        if (!list.Ok) throw new InvalidOperationException($"herdr pane list failed (exit {list.ExitCode}): {list.Stderr.Trim()}");
        foreach (var (pane, thread) in CodexPanes(list.Stdout))
        {
            var info = await runner.RunAsync(herdr, ["pane", "process-info", "--pane", pane], Timeout, ct).ConfigureAwait(false);
            if (info.Ok && ForegroundPids(info.Stdout).Any(ancestors.Contains)) return new Match(pane, thread);
        }
        return null;
    }

    /// <summary>Codex panes in <c>herdr pane list</c> output, with the thread herdr reports (or null).</summary>
    internal static List<(string Pane, string? Thread)> CodexPanes(string json)
    {
        var result = new List<(string, string?)>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var r) || !r.TryGetProperty("panes", out var panes)) return result;
        foreach (var p in panes.EnumerateArray())
        {
            if (Str(p, "agent") != AgentKinds.Codex || Str(p, "pane_id") is not { } id) continue;
            string? thread = null;
            if (p.TryGetProperty("agent_session", out var s) && s.ValueKind == JsonValueKind.Object && Str(s, "agent") == AgentKinds.Codex)
                thread = Str(s, "value");
            result.Add((id, thread));
        }
        return result;
    }

    /// <summary>Pids of <c>foreground_processes</c> in <c>herdr pane process-info</c> output.</summary>
    internal static List<int> ForegroundPids(string json)
    {
        var result = new List<int>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("result", out var r) || !r.TryGetProperty("process_info", out var info)
            || !info.TryGetProperty("foreground_processes", out var procs) || procs.ValueKind != JsonValueKind.Array) return result;
        foreach (var p in procs.EnumerateArray())
            if (p.TryGetProperty("pid", out var pid) && pid.TryGetInt32(out var n)) result.Add(n);
        return result;
    }

    /// <summary>This process's ancestors, nearest first (the agent, then its parents), up to <paramref name="max"/>.</summary>
    public static HashSet<int> Ancestors(int pid, int max = 8)
    {
        var result = new HashSet<int>();
        for (var i = 0; i < max && ProcessTree.Parent(pid) is { } parent && result.Add(parent.Pid); i++) pid = parent.Pid;
        return result;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
