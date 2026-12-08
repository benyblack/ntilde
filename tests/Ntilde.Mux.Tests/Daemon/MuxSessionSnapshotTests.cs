using System.Text.Json;
using Ntilde.Mux.Contracts;
using Ntilde.Mux.Daemon;
using Ntilde.Mux.Tests.Support;
using Ntilde.Mux.Transport;

namespace Ntilde.Mux.Tests.Daemon;

public sealed class MuxSessionSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nmxs" + Guid.NewGuid().ToString("N")[..8]);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Descriptor => MuxDiscovery.GetDescriptorPath(_root);
    private string Endpoint => MuxDiscovery.GetDefaultEndpoint(_root);
    private string Snapshot => Path.Combine(Path.GetDirectoryName(Descriptor)!, MuxSessionSnapshot.FileName);

    [Fact]
    public async Task Restart_restores_attached_and_detached_ids_in_their_last_working_directories()
    {
        string start = NewDirectory("start");
        string changed = NewDirectory("new dir");
        var firstFactory = new ScriptedSessionFactory();
        using var first = NewHost(firstFactory, out MuxServer server);
        first.Start();

        using MuxClient client = await ConnectAsync();
        Guid attached = await client.SpawnAsync(new SpawnParams
        {
            Command = "test-program",
            Arguments = "private-argument",
            EnvironmentOverrides = new Dictionary<string, string> { ["EXAMPLE"] = "private-value" },
            StartingDirectory = start,
            Title = "workspace",
            Cols = 100,
            Rows = 40,
        }, Ct);
        Guid detached = await client.SpawnAsync(new SpawnParams { Command = "", StartingDirectory = start }, Ct);
        await MuxTestHost.AttachPaneAsync(client, attached, new MuxPresentation
        {
            Cols = 100,
            Rows = 40,
            CellWidthPx = 10,
            CellHeightPx = 20,
        });
        ClientPaneModel detachedPane = await MuxTestHost.AttachPaneAsync(client, detached);
        detachedPane.Session.Detach(userDetached: true);

        firstFactory.LastScriptedSession!.Emit($"\u001b]7;{new Uri(changed).AbsoluteUri}\u0007");
        await client.PingAsync(Ct);
        Assert.True(server.TryGetSession(detached, out HeadlessTerminalSession? detachedSession));
        await detachedSession.FlushAsync().WaitAsync(Ct);
        Assert.True(detachedSession.DetachedByUser);
        await client.ShutdownServerAsync(Ct);
        Assert.Equal("shutdown", await first.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct));

        string json = File.ReadAllText(Snapshot);
        Assert.DoesNotContain("private-argument", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-value", json, StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Snapshot));

        var secondFactory = new ScriptedSessionFactory();
        using var second = NewHost(secondFactory, out _);
        second.Start();
        using MuxClient reconnected = await ConnectAsync();
        IReadOnlyList<SessionSummary> sessions = await reconnected.ListSessionsAsync(Ct);
        Assert.Equal(2, sessions.Count);
        SessionSummary firstSession = Assert.Single(sessions, s => s.SessionId == attached);
        SessionSummary secondSession = Assert.Single(sessions, s => s.SessionId == detached);
        Assert.Equal((start, "workspace", 100, 40), (firstSession.Cwd, firstSession.Title, firstSession.Cols, firstSession.Rows));
        Assert.Equal(changed, secondSession.Cwd);
        Assert.True(secondSession.DetachedByUser);
        Assert.All(sessions, s =>
        {
            Assert.True(s.Running);
            Assert.Equal(MuxSessionRestoreState.ShellRestored, s.RestoreState);
        });
        Assert.All(secondFactory.Requests, request =>
        {
            Assert.Empty(request.Command);
            Assert.Empty(request.Arguments);
            Assert.Single(request.EnvironmentOverrides!);
        });
        Assert.Equal(new[] { changed, start }.Order(), secondFactory.Requests.Select(r => r.StartingDirectory).Order());
        ClientPaneModel reattached = await MuxTestHost.AttachPaneAsync(reconnected, detached);
        Assert.NotNull(reattached.LastSnapshot);
    }

    [Fact]
    public async Task Restart_consumes_the_program_record_and_restores_the_detached_session()
    {
        string cwd = NewDirectory("workspace");
        string programCwd = NewDirectory("program dir");
        string executable = Environment.ProcessPath!;
        var policy = ProgramResumeTests.Policy(executable);
        Guid muxId = Guid.NewGuid();
        Guid programId = Guid.NewGuid();
        SavedProgramResume record = policy.Match([executable, "--session", programId.ToString("D")], programCwd)!;
        WriteSnapshot(new(muxId, cwd, "workspace", 80, 24, 0, Ntilde.VT.SixelRasterPolicy.EnabledVersion, 0,
            DetachedByUser: true, record));

        var factory = new ScriptedSessionFactory();
        using var host = NewHost(factory, out MuxServer server);
        server.ProgramResumePolicy = policy;
        host.Start();

        var launch = Assert.Single(factory.Requests);
        Assert.Equal((executable, $"--session {programId:D}", programCwd), (launch.Command, launch.Arguments, launch.StartingDirectory));
        Assert.DoesNotContain(programId.ToString("D"), File.ReadAllText(Snapshot), StringComparison.OrdinalIgnoreCase);
        using MuxClient client = await ConnectAsync();
        SessionSummary session = Assert.Single(await client.ListSessionsAsync(Ct));
        Assert.Equal((muxId, programCwd, true), (session.SessionId, session.Cwd, session.DetachedByUser));
        Assert.Equal(MuxSessionRestoreState.ProgramRestarted, session.RestoreState);
        Guid other = await MuxTestHost.SpawnAsync(client);
        Assert.NotEqual(muxId, other);
        Assert.Equal(MuxSessionRestoreState.Live,
            Assert.Single(await client.ListSessionsAsync(Ct), s => s.SessionId == other).RestoreState);
        Assert.NotEqual(launch.EnvironmentOverrides![ProgramResumeReport.TokenVariable],
            factory.LastScriptedSession!.Request.EnvironmentOverrides![ProgramResumeReport.TokenVariable]);

        host.RequestStop("test");
        var later = new ScriptedSessionFactory();
        using var next = NewHost(later, out MuxServer nextServer);
        nextServer.ProgramResumePolicy = policy;
        next.Start();
        Assert.Equal(2, later.Requests.Count);
        Assert.All(later.Requests, request => Assert.Empty(request.Command));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_falls_back_to_the_saved_shell_if_the_program_is_unavailable(bool launchFails)
    {
        string cwd = NewDirectory("workspace");
        string programCwd = NewDirectory("program");
        string executable = Environment.ProcessPath!;
        var policy = ProgramResumeTests.Policy(executable);
        Guid id = Guid.NewGuid();
        var record = policy.Match([executable, "--session", Guid.NewGuid().ToString("D")], programCwd);
        WriteSnapshot(new(id, cwd, "", 80, 24, 0, 0, 0, DetachedByUser: true, record));
        if (!launchFails) Directory.Delete(programCwd);

        var factory = new ScriptedSessionFactory { FailNext = launchFails };
        using var host = NewHost(factory, out MuxServer server);
        server.ProgramResumePolicy = policy;
        host.Start();
        Assert.Equal(launchFails ? 2 : 1, factory.Requests.Count);
        Assert.Empty(factory.Requests.Last().Command);
        using MuxClient client = await ConnectAsync();
        SessionSummary session = Assert.Single(await client.ListSessionsAsync(Ct));
        Assert.Equal((id, cwd, true), (session.SessionId, session.Cwd, session.DetachedByUser));
        Assert.Equal(MuxSessionRestoreState.ShellFallback, session.RestoreState);
    }

    [Fact]
    public async Task Checkpoints_drop_explicitly_killed_and_naturally_exited_sessions()
    {
        var factory = new ScriptedSessionFactory();
        using var host = NewHost(factory, out MuxServer server);
        host.Start();
        using MuxClient client = await ConnectAsync();
        Guid killed = await MuxTestHost.SpawnAsync(client);
        Guid exited = await MuxTestHost.SpawnAsync(client);
        Assert.Contains(killed.ToString("D"), File.ReadAllText(Snapshot), StringComparison.OrdinalIgnoreCase);

        await client.KillAsync(killed, Ct);
        Assert.DoesNotContain(killed.ToString("D"), File.ReadAllText(Snapshot), StringComparison.OrdinalIgnoreCase);
        factory.LastScriptedSession!.Exit(0);
        Assert.True(server.TryGetSession(exited, out HeadlessTerminalSession? session));
        await session.FlushAsync().WaitAsync(Ct);
        host.TickForTest();
        Assert.DoesNotContain(exited.ToString("D"), File.ReadAllText(Snapshot), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Missing_working_directory_uses_home_with_the_same_id()
    {
        string deleted = NewDirectory("deleted");
        using var first = NewHost(new ScriptedSessionFactory(), out _);
        first.Start();
        using MuxClient client = await ConnectAsync();
        Guid id = await client.SpawnAsync(new SpawnParams { Command = "", StartingDirectory = deleted }, Ct);
        first.RequestStop("test");
        Directory.Delete(deleted);

        var factory = new ScriptedSessionFactory();
        using var second = NewHost(factory, out _);
        second.Start();
        using MuxClient restored = await ConnectAsync();
        Assert.Equal(id, Assert.Single(await restored.ListSessionsAsync(Ct)).SessionId);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Assert.Single(factory.Requests).StartingDirectory);
    }

    [Fact]
    public async Task A_failed_shell_launch_remains_in_the_snapshot_for_the_next_restart()
    {
        string cwd = NewDirectory("workspace");
        using var first = NewHost(new ScriptedSessionFactory(), out _);
        first.Start();
        using MuxClient client = await ConnectAsync();
        Guid saved = await client.SpawnAsync(new SpawnParams { Command = "", StartingDirectory = cwd }, Ct);
        first.RequestStop("test");

        using var second = NewHost(new ScriptedSessionFactory { FailNext = true }, out _);
        second.Start();
        using MuxClient whenUnavailable = await ConnectAsync();
        Assert.Empty(await whenUnavailable.ListSessionsAsync(Ct));
        Guid other = await MuxTestHost.SpawnAsync(whenUnavailable);
        second.RequestStop("test");

        using var third = NewHost(new ScriptedSessionFactory(), out _);
        third.Start();
        using MuxClient reconnected = await ConnectAsync();
        IReadOnlyList<SessionSummary> sessions = await reconnected.ListSessionsAsync(Ct);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(cwd, Assert.Single(sessions, session => session.SessionId == saved).Cwd);
        Assert.Contains(sessions, session => session.SessionId == other);
    }

    [Fact]
    public async Task A_daemon_that_lost_its_descriptor_cannot_overwrite_the_successors_snapshot()
    {
        using var host = NewHost(new ScriptedSessionFactory(), out _);
        host.Start();
        using MuxClient client = await ConnectAsync();
        Guid older = await MuxTestHost.SpawnAsync(client);
        string successorSnapshot = File.ReadAllText(Snapshot).Replace(older.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.OrdinalIgnoreCase);
        Assert.True(MuxDiscovery.TryReadDescriptor(Descriptor, out MuxEndpointDescriptor? descriptor));
        MuxDiscovery.WriteDescriptor(Descriptor, descriptor with { Pid = descriptor.Pid + 1 });
        File.WriteAllText(Snapshot, successorSnapshot);

        await client.KillAsync(older, Ct);
        host.RequestStop("test");
        Assert.Equal(successorSnapshot, File.ReadAllText(Snapshot));
    }

    [Fact]
    public async Task A_corrupt_snapshot_does_not_prevent_serving_or_checkpointing()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Snapshot)!);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Path.GetDirectoryName(Snapshot)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Snapshot, "{");

        using var host = NewHost(new ScriptedSessionFactory(), out _);
        host.Start();
        using MuxClient client = await ConnectAsync();
        Assert.Empty(await client.ListSessionsAsync(Ct));
        Guid recovered = await MuxTestHost.SpawnAsync(client);
        Assert.Contains(recovered.ToString("D"), File.ReadAllText(Snapshot), StringComparison.OrdinalIgnoreCase);
    }

    private MuxDaemonHost NewHost(ScriptedSessionFactory factory, out MuxServer server)
    {
        server = new MuxServer(factory);
        return new MuxDaemonHost(server, new MuxDaemonOptions
        {
            DescriptorPath = Descriptor,
            Endpoint = Endpoint,
            IdleExitAfter = TimeSpan.Zero,
            TickInterval = TimeSpan.FromMinutes(1),
            PersistSessions = true,
        });
    }

    private string NewDirectory(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    private void WriteSnapshot(MuxSavedSession session)
    {
        string directory = Path.GetDirectoryName(Snapshot)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.WriteAllText(Snapshot, JsonSerializer.Serialize(new MuxSavedSessions(1, [session]),
            MuxSnapshotJsonContext.Default.MuxSavedSessions));
    }

    private Task<MuxClient> ConnectAsync() =>
        MuxClient.ConnectAsync(MuxEndpointConnector.Connect(Endpoint, TimeSpan.FromSeconds(5)), null, Ct);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
