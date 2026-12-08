using System.Text.Json;
using System.Text.Json.Serialization;
using Ntilde.Mux.Contracts;

namespace Ntilde.Mux.Daemon;

/// <summary>Restart metadata, held under the daemon's root lock and written atomically.</summary>
internal sealed class MuxSessionSnapshot(string descriptorPath, int ownerPid, Action<string> log)
{
    private const int Version = 1;
    internal const string FileName = "mux-sessions.json";
    private readonly string _path = Path.Combine(Path.GetDirectoryName(descriptorPath)!, FileName);
    private MuxSavedSession[] _saved = [];
    // A shell may be temporarily unavailable while the rest of the daemon can serve normally.
    private readonly Dictionary<Guid, MuxSavedSession> _pendingRestore = new();
    private bool _canSave = true;
    private string? _lastWriteError;

    internal void Restore(MuxServer server)
    {
        MuxSavedSession[]? sessions = Read();
        if (sessions is null) return;

        sessions = sessions.OrderBy(s => s.Id).ToArray();
        _saved = sessions;
        // Consume restart instructions before running any program. A second daemon restart
        // needs a new report from the resumed process.
        bool resume = _saved.Any(s => s.ProgramResume is not null) &&
            Write(_saved.Select(s => s with { ProgramResume = null }).ToArray());
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (MuxSavedSession saved in sessions)
        {
            string cwd = LocalShellSessionFactory.ResolveWorkingDirectory(saved.WorkingDirectory, home, Directory.Exists);
            var shell = new SpawnParams
            {
                Command = string.Empty,
                SessionId = saved.Id.ToString("D"),
                StartingDirectory = cwd,
                Title = saved.Title,
                Cols = saved.Cols,
                Rows = saved.Rows,
                MaxHistory = saved.HistoryRows,
                RequiredSixelRasterPolicy = saved.SixelPolicy,
                RequiredImagePolicy = saved.ImagePolicy,
                CellWidthPx = saved.SixelPolicy == 0 ? null : saved.CellWidth ?? 10,
                CellHeightPx = saved.SixelPolicy == 0 ? null : saved.CellHeight ?? 20,
            };
            try
            {
                if (resume && server.ProgramResumePolicy?.Resolve(saved.ProgramResume) is { } launch)
                {
                    try
                    {
                        server.Spawn(shell with
                        {
                            Command = launch.Executable,
                            Arguments = launch.Arguments,
                            StartingDirectory = launch.WorkingDirectory,
                        }, MuxSessionRestoreState.ProgramRestarted, detachedByUser: saved.DetachedByUser,
                            restoredProgram: saved.ProgramResume);
                        continue;
                    }
                    catch (MuxRequestException ex) when (ex.Code == MuxErrorCodes.SpawnFailed)
                    {
                        log($"[MuxDaemon] could not resume program for session {saved.Id}; opening a login shell");
                    }
                }
                var restoreState = saved.ProgramResume is null
                    ? MuxSessionRestoreState.ShellRestored
                    : MuxSessionRestoreState.ShellFallback;
                server.Spawn(shell, restoreState, detachedByUser: saved.DetachedByUser);
            }
            catch (MuxRequestException ex)
            {
                if (ex.Code == MuxErrorCodes.SpawnFailed) _pendingRestore[saved.Id] = saved with { ProgramResume = null };
                log($"[MuxDaemon] could not restore session {saved.Id}: {ex.Message}");
            }
        }
    }

    private MuxSavedSession[]? Read()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            MuxSavedSessions? snapshot = JsonSerializer.Deserialize(file, MuxSnapshotJsonContext.Default.MuxSavedSessions);
            if (snapshot is null || snapshot.Version < 1)
                throw new JsonException("Missing snapshot version.");
            if (snapshot.Version != Version)
            {
                _canSave = false;
                log($"[MuxDaemon] unsupported session snapshot version {snapshot.Version}");
                return null;
            }

            if (snapshot.Sessions is null || snapshot.Sessions.Any(s => s is null))
                throw new JsonException("Missing sessions.");
            return snapshot.Sessions;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (JsonException ex)
        {
            log($"[MuxDaemon] could not read the session snapshot: {ex.Message}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _canSave = false;
            log($"[MuxDaemon] could not read the session snapshot: {ex.Message}");
            return null;
        }
    }

    internal void Save(MuxServer server)
    {
        if (!_canSave) return;
        ICollection<HeadlessTerminalSession> current = server.SessionsForCheckpoint();
        foreach (HeadlessTerminalSession session in current) _pendingRestore.Remove(session.Id);
        IEnumerable<MuxSavedSession> live = current
            .Where(s => !s.IsExited && !s.IsFaulted && s.Inner.IsProcessRunning)
            .Select(s => new MuxSavedSession(s.Id, SessionWorkingDirectory.Read(s), s.Title, s.Cols, s.Rows,
                s.HistoryRetentionRows, s.RequiredSixelRasterPolicy, s.RequiredImagePolicy, s.DetachedByUser,
                s.ProgramResume?.Capture(s), s.RequiredSixelRasterPolicy == 0 ? null : s.InitialCellWidth,
                s.RequiredSixelRasterPolicy == 0 ? null : s.InitialCellHeight));
        MuxSavedSession[] sessions = live.Concat(_pendingRestore.Values)
            .OrderBy(s => s.Id)
            .ToArray();
        if (sessions.AsSpan().SequenceEqual(_saved)) return;
        Write(sessions);
    }

    private bool Write(MuxSavedSession[] sessions)
    {
        // A daemon can lose the directory entry for the lock it holds. Use a unique temp file
        // and recheck the descriptor after flushing so the old daemon cannot publish over its successor.
        if (!OwnsDescriptor()) return false;
        string temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(file, new MuxSavedSessions(Version, sessions), MuxSnapshotJsonContext.Default.MuxSavedSessions);
                file.Flush(flushToDisk: true);
            }

            if (!OwnsDescriptor()) return false;
            File.Move(temp, _path, overwrite: true);
            _saved = sessions;
            _lastWriteError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (ex.Message != _lastWriteError) log($"[MuxDaemon] could not save the session snapshot: {ex.Message}");
            _lastWriteError = ex.Message;
            return false;
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private bool OwnsDescriptor() =>
        MuxDiscovery.TryReadDescriptor(descriptorPath, out MuxEndpointDescriptor? descriptor) && descriptor.Pid == ownerPid;
}

internal sealed record MuxSavedSession(Guid Id, string? WorkingDirectory, string Title, int Cols, int Rows,
    int HistoryRows, int SixelPolicy, int ImagePolicy, bool DetachedByUser, SavedProgramResume? ProgramResume = null,
    float? CellWidth = null, float? CellHeight = null);

internal sealed record MuxSavedSessions(int Version, MuxSavedSession[] Sessions);

[JsonSerializable(typeof(MuxSavedSessions))]
internal sealed partial class MuxSnapshotJsonContext : JsonSerializerContext;
