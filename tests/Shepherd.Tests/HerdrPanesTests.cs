using Shepherd.Mcp;
using Shepherd.Protocol;

namespace Shepherd.Tests;

/// <summary>ADR-0014: a Codex finds its herdr pane by process and takes the pane's thread.</summary>
public class HerdrPanesTests
{
    // Trimmed from real herdr 0.9.5 output (2026-11-23).
    private const string PaneList = """
        {"id":"cli:pane:list","result":{"panes":[
          {"agent":"claude","agent_session":{"agent":"claude","kind":"id","source":"herdr:claude","value":"2f9c2bfe"},"cwd":"C:\\work\\shepherd","pane_id":"w1:p1"},
          {"agent":"codex","agent_session":{"agent":"codex","kind":"id","source":"herdr:codex","value":"01a1f2d6-thread-a"},"cwd":"C:\\work\\mi-app","pane_id":"w8:p2"},
          {"agent":"codex","agent_session":{"agent":"codex","kind":"id","source":"herdr:codex","value":"01a1f2e0-thread-b"},"cwd":"C:\\work\\mi-app","pane_id":"w8:p4"},
          {"agent":"codex","agent_status":"idle","cwd":"C:\\work\\mi-proyecto","pane_id":"wC:p2"},
          {"agent_status":"unknown","cwd":"C:\\work\\otro","pane_id":"wA:p2"}
        ],"type":"pane_list"}}
        """;

    private static string ProcessInfo(string pane, params int[] pids)
    {
        var procs = string.Join(",", pids.Select(p => "{\"name\":\"node.exe\",\"pid\":" + p + "}"));
        return "{\"id\":\"cli:pane:process_info\",\"result\":{\"process_info\":{\"foreground_processes\":[" + procs
            + "],\"pane_id\":\"" + pane + "\",\"shell_pid\":1},\"type\":\"pane_process_info\"}}";
    }

    /// <summary>Answers herdr commands from a script.</summary>
    private sealed class ScriptedHerdr(Dictionary<string, CommandResult> answers) : ICommandRunner
    {
        public List<string> Calls { get; } = [];

        public Task<CommandResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
        {
            var key = string.Join(' ', args);
            lock (Calls) Calls.Add(key);
            return Task.FromResult(answers.TryGetValue(key, out var r) ? r : new CommandResult(1, "", $"unexpected: {key}"));
        }
    }

    private static CommandResult Ok(string stdout) => new(0, stdout, "");

    [Fact]
    public void Only_codex_panes_are_listed_with_their_thread()
    {
        var panes = HerdrPanes.CodexPanes(PaneList);
        Assert.Equal([("w8:p2", "01a1f2d6-thread-a"), ("w8:p4", "01a1f2e0-thread-b"), ("wC:p2", (string?)null)], panes);
    }

    [Fact]
    public void Foreground_pids_are_read_from_process_info()
    {
        Assert.Equal([18980], HerdrPanes.ForegroundPids(ProcessInfo("wC:p2", 18980)));
        Assert.Empty(HerdrPanes.ForegroundPids("""{"result":{"process_info":{}}}"""));
    }

    [Fact]
    public async Task Two_codex_in_the_same_folder_are_told_apart_by_process()
    {
        var herdr = new ScriptedHerdr(new()
        {
            ["pane list"] = Ok(PaneList),
            ["pane process-info --pane w8:p2"] = Ok(ProcessInfo("w8:p2", 500)),
            ["pane process-info --pane w8:p4"] = Ok(ProcessInfo("w8:p4", 600)),
            ["pane process-info --pane wC:p2"] = Ok(ProcessInfo("wC:p2", 700)),
        });

        // codex.exe 601 → node.exe 600 (foreground of w8:p4) → shell
        var match = await HerdrPanes.FindAsync(herdr, "herdr", new HashSet<int> { 601, 600, 42 }, CancellationToken.None);
        Assert.Equal(new HerdrPanes.Match("w8:p4", "01a1f2e0-thread-b"), match);
    }

    [Fact]
    public async Task A_pane_without_a_thread_yet_matches_without_one_and_strangers_match_nothing()
    {
        var herdr = new ScriptedHerdr(new()
        {
            ["pane list"] = Ok(PaneList),
            ["pane process-info --pane w8:p2"] = Ok(ProcessInfo("w8:p2", 500)),
            ["pane process-info --pane w8:p4"] = Ok(ProcessInfo("w8:p4", 600)),
            ["pane process-info --pane wC:p2"] = Ok(ProcessInfo("wC:p2", 700)),
        });

        Assert.Equal(new HerdrPanes.Match("wC:p2", null), await HerdrPanes.FindAsync(herdr, "herdr", new HashSet<int> { 700 }, CancellationToken.None));
        Assert.Null(await HerdrPanes.FindAsync(herdr, "herdr", new HashSet<int> { 999 }, CancellationToken.None));
    }

    [Fact]
    public async Task A_failing_herdr_is_reported()
    {
        var herdr = new ScriptedHerdr([]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => HerdrPanes.FindAsync(herdr, "herdr", new HashSet<int> { 1 }, CancellationToken.None));
    }

    [Fact]
    public async Task A_codex_without_a_thread_gets_it_from_herdr_and_can_be_woken()
    {
        await using var b = await TestBroker.StartAsync();
        await using var lead = await b.AgentAsync("lead");

        // herdr does not know the thread at first (nobody typed yet), then it does.
        var answers = new Queue<HerdrPanes.Match?>([null, new("wC:p2", null), new("wC:p2", "thread-h")]);
        await using var link = new BrokerLink(b.Connect, _ => { })
        {
            HerdrLookup = _ => Task.FromResult(answers.Count > 1 ? answers.Dequeue() : answers.Peek()),
            HerdrEvery = TimeSpan.FromMilliseconds(50),
        };
        link.Start(new AgentIdentity { Kind = AgentKinds.Codex, SessionKey = "codex:pid:601", RequestedName = "dev", Cwd = "C:\\w" });

        await BrokerTests.WaitUntil(async () =>
            (await lead.ListAgentsAsync()).Agents.SingleOrDefault(a => a.Name == "dev") is { Wakeable: true, HerdrPaneId: "wC:p2" });

        var sent = await lead.SendAsync(new SendParams { To = ["dev"], Body = "hi" });
        Assert.Null(sent.NotWoken);
        await BrokerTests.WaitUntil(() => b.Runner.Calls.Any(c => c.Args.Contains("thread-h")));
    }

    [Fact]
    public async Task A_thread_from_meta_wins_over_herdr()
    {
        await using var b = await TestBroker.StartAsync();
        await using var lead = await b.AgentAsync("lead");
        var lookups = 0;
        await using var link = new BrokerLink(b.Connect, _ => { })
        {
            HerdrLookup = _ => { Interlocked.Increment(ref lookups); return Task.FromResult<HerdrPanes.Match?>(null); },
            HerdrEvery = TimeSpan.FromMilliseconds(50),
        };
        link.Start(new AgentIdentity { Kind = AgentKinds.Codex, SessionKey = "codex:pid:602", RequestedName = "dev", Cwd = "C:\\w" });
        await BrokerTests.WaitUntil(() => Volatile.Read(ref lookups) > 0);

        await link.ObserveThreadIdAsync("thread-meta", CancellationToken.None);
        var seen = Volatile.Read(ref lookups);
        await Task.Delay(300);
        Assert.True(Volatile.Read(ref lookups) <= seen + 1); // the loop stops once there is a thread
        Assert.True((await lead.ListAgentsAsync()).Agents.Single(a => a.Name == "dev").Wakeable);
    }
}
