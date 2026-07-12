using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using RoslynNavigator.Responses;

namespace RoslynNavigator;

public enum WorkspaceState { NotStarted, Loading, Ready, Error }

/// <summary>
/// Owns the MSBuildWorkspace lifecycle: load once, keep warm, cache compilations
/// (LRU under lazy loading), and refresh edited documents on demand. No
/// FileSystemWatcher — on-demand refresh avoids inotify exhaustion on large trees.
/// </summary>
public sealed class WorkspaceManager(ILogger<WorkspaceManager> logger) : IDisposable
{
    private const int LazyLoadThreshold = 50;
    private const int MaxCachedCompilations = 40;
    private static readonly long RefreshCooldownTicks = TimeSpan.FromSeconds(3).Ticks;

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<ProjectId, Compilation> _compilations = new();
    private readonly ConcurrentDictionary<ProjectId, long> _accessOrder = new();
    private readonly ConcurrentDictionary<DocumentId, DocInfo> _docs = new();
    private readonly ConcurrentDictionary<string, DateTime> _projectFileTimes = new();
    private long _accessCounter;
    private long _lastRefreshTicks;
    private int _diagnosticCount;

    private MSBuildWorkspace? _workspace;
    private Solution? _solution;
    private string? _solutionPath;
    private string? _error;

    public WorkspaceState State { get; private set; } = WorkspaceState.NotStarted;
    public int ProjectCount => _solution?.ProjectIds.Count ?? 0;
    public bool IsLazyLoading => ProjectCount > LazyLoadThreshold;

    public Solution? GetSolution() => _solution;

    /// <summary>Solution directory, for relativizing paths in compact output. Null before load.</summary>
    public string? GetSolutionDirectory() => _solutionPath is null ? null : Path.GetDirectoryName(_solutionPath);

    public async Task LoadSolutionAsync(string solutionPath, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            State = WorkspaceState.Loading;
            _solutionPath = solutionPath;
            _error = null;
            _diagnosticCount = 0;
            logger.LogInformation("Loading solution: {Path}", solutionPath);

            _workspace?.Dispose();
            _workspace = MSBuildWorkspace.Create();

            // DiAS mixes net8.0 + net10.0 with no Central Package Management, so the
            // graph evaluation emits many non-fatal NuGet diagnostics (e.g. NU1605
            // downgrades). These do NOT stop projects from loading, so we record them
            // at Debug and report only a count — never as errors.
            _workspace.RegisterWorkspaceFailedHandler(e =>
            {
                Interlocked.Increment(ref _diagnosticCount);
                logger.LogDebug("Workspace diagnostic ({Kind}): {Message}", e.Diagnostic.Kind, e.Diagnostic.Message);
            });

            _solution = await _workspace.OpenSolutionAsync(solutionPath, cancellationToken: ct);
            logger.LogInformation("Opened {Count} project instances (multi-targeted projects count once per TFM).",
                _solution.ProjectIds.Count);

            if (!IsLazyLoading)
                await WarmAsync(ct);
            else
                logger.LogInformation("Large solution ({Count} projects): lazy compilation loading enabled.",
                    _solution.ProjectIds.Count);

            SnapshotTimestamps();
            State = WorkspaceState.Ready;
            logger.LogInformation("Workspace ready. {Count} non-fatal load diagnostics suppressed (enable Debug to inspect).",
                _diagnosticCount);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            State = WorkspaceState.Error;
            logger.LogError(ex, "Failed to load solution.");
            throw;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<Compilation?> GetCompilationAsync(ProjectId id, CancellationToken ct = default)
    {
        if (_compilations.TryGetValue(id, out var cached))
        {
            _accessOrder[id] = Interlocked.Increment(ref _accessCounter);
            return cached;
        }

        var project = _solution?.GetProject(id);
        if (project is null) return null;

        var compilation = await project.GetCompilationAsync(ct);
        if (compilation is not null)
        {
            EvictIfNeeded();
            _compilations[id] = compilation;
            _accessOrder[id] = Interlocked.Increment(ref _accessCounter);
        }
        return compilation;
    }

    private void EvictIfNeeded()
    {
        if (!IsLazyLoading || _compilations.Count < MaxCachedCompilations) return;

        var toEvict = _accessOrder
            .OrderBy(kvp => kvp.Value)
            .Take(_compilations.Count - MaxCachedCompilations + 1)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var id in toEvict)
        {
            _compilations.TryRemove(id, out _);
            _accessOrder.TryRemove(id, out _);
        }
    }

    private async Task WarmAsync(CancellationToken ct)
    {
        if (_solution is null) return;
        await Parallel.ForEachAsync(
            _solution.ProjectIds,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (id, token) => await GetCompilationAsync(id, token));
    }

    public string GetStatusMessage() => State switch
    {
        WorkspaceState.NotStarted => "Workspace not started.",
        WorkspaceState.Loading => "Workspace is loading the DiAS solution. The first load of a large solution can take several minutes — try again shortly.",
        WorkspaceState.Error => $"Workspace failed to load: {_error}",
        WorkspaceState.Ready => "Workspace is ready.",
        _ => "Unknown workspace state."
    };

    /// <summary>Null when ready (after refreshing edited files); otherwise a JSON status string.</summary>
    public async Task<string?> EnsureReadyOrStatusAsync(CancellationToken ct)
    {
        if (State == WorkspaceState.Ready)
        {
            await RefreshChangedAsync(ct);
            return null;
        }
        return JsonSerializer.Serialize(new StatusResponse(State.ToString(), GetStatusMessage()));
    }

    private void SnapshotTimestamps()
    {
        if (_solution is null) return;
        _docs.Clear();
        _projectFileTimes.Clear();

        foreach (var projectId in _solution.ProjectIds)
        {
            var project = _solution.GetProject(projectId);
            if (project is null) continue;

            if (project.FilePath is not null && File.Exists(project.FilePath))
                _projectFileTimes[project.FilePath] = File.GetLastWriteTimeUtc(project.FilePath);

            foreach (var document in project.Documents)
            {
                if (document.FilePath is null) continue;
                var writeTime = File.GetLastWriteTimeUtc(document.FilePath);
                if (writeTime.Year < 1900) continue; // missing file sentinel
                _docs[document.Id] = new DocInfo(document.FilePath, projectId, writeTime);
            }
        }

        logger.LogInformation("Indexed {Docs} documents across {Projects} distinct projects.",
            _docs.Count, _projectFileTimes.Count);
    }

    private readonly record struct DocInfo(string FilePath, ProjectId ProjectId, DateTime LastWriteUtc);

    /// <summary>
    /// On-demand refresh (cooldown-gated). A changed .csproj triggers a full reload;
    /// otherwise edited documents have their text re-applied and their project's
    /// compilation invalidated. New/deleted files require a server restart.
    /// </summary>
    public async Task RefreshChangedAsync(CancellationToken ct = default)
    {
        if (_solution is null || _solutionPath is null) return;

        var now = DateTime.UtcNow.Ticks;
        if (now - Interlocked.Read(ref _lastRefreshTicks) < RefreshCooldownTicks) return;
        Interlocked.Exchange(ref _lastRefreshTicks, now);

        foreach (var (path, known) in _projectFileTimes)
        {
            if (File.GetLastWriteTimeUtc(path) > known)
            {
                logger.LogInformation("Project file changed; reloading solution.");
                _compilations.Clear();
                _accessOrder.Clear();
                await LoadSolutionAsync(_solutionPath, ct);
                return;
            }
        }

        var changed = new List<(DocumentId Id, DocInfo Info)>();
        foreach (var (id, info) in _docs)
        {
            var writeTime = File.GetLastWriteTimeUtc(info.FilePath);
            if (writeTime > info.LastWriteUtc)
                changed.Add((id, info with { LastWriteUtc = writeTime }));
        }
        if (changed.Count == 0) return;

        await _writeLock.WaitAsync(ct);
        try
        {
            foreach (var (id, info) in changed)
            {
                var text = await File.ReadAllTextAsync(info.FilePath, ct);
                _solution = _solution!.WithDocumentText(id, SourceText.From(text));
                _docs[id] = info;
                _compilations.TryRemove(info.ProjectId, out _);
                _accessOrder.TryRemove(info.ProjectId, out _);
            }
            logger.LogDebug("Refreshed {Count} edited documents.", changed.Count);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _workspace?.Dispose();
        _writeLock.Dispose();
    }
}
