namespace Ntilde.Arena;

/// <summary>One run's frozen patches. Only the original, unredacted patch may be adopted.</summary>
public sealed class ArenaReview
{
    private readonly string _repository;
    private readonly string _head;
    private readonly IReadOnlyList<ArenaCandidate> _candidates;
    private readonly IReadOnlyList<ArenaCheck> _checks;
    private int _applying;

    internal ArenaReview(string repository, string head, IReadOnlyList<Submission> submissions,
        IReadOnlyList<ArenaCheck> checks, bool blind)
    {
        _repository = repository;
        _head = head;
        _candidates = submissions.Select(s => new ArenaCandidate(s.Label, s.Agent,
            s.Patch?.Implementation + s.Patch?.Tests, s.Error, !string.IsNullOrEmpty(s.Patch?.Implementation))).ToList().AsReadOnly();
        _checks = checks;
        // There is nothing to vote on if all agents failed. Show the actionable errors immediately.
        blind &= _candidates.Any(candidate => candidate.CanApply);
        IsBlind = blind;
        Candidates = blind ? _candidates.Select(Mask).ToList().AsReadOnly() : _candidates;
        Checks = blind ? checks.Select(c => c with { Details = "Choose a patch to reveal the test output." })
            .ToList().AsReadOnly() : checks;
    }

    public IReadOnlyList<ArenaCandidate> Candidates { get; private set; }
    public IReadOnlyList<ArenaCheck> Checks { get; private set; }
    public bool IsBlind { get; private set; }
    public string? Choice { get; private set; }

    private static ArenaCandidate Mask(ArenaCandidate candidate)
    {
        var diff = candidate.Diff;
        foreach (var name in new[] { "Claude Code", "ClaudeCode", "Claude", "Codex", "OpenCode", "OpenAI", "Anthropic" })
        {
            diff = diff.Replace(name, "[hidden]", StringComparison.OrdinalIgnoreCase);
        }
        return candidate with
        {
            Agent = null,
            Diff = diff,
            Error = candidate.Error == null ? null : "Incomplete submission. Reveal for details."
        };
    }

    public void Reveal(string label)
    {
        if (!_candidates.Any(c => c.Label == label && c.CanApply))
        {
            throw new ArgumentException("Choose a candidate with an implementation.", nameof(label));
        }
        Choice ??= label;
        IsBlind = false;
        Candidates = _candidates;
        Checks = _checks;
    }

    public async Task ApplyAsync(string label, CancellationToken cancellationToken)
    {
        if (IsBlind) throw new InvalidOperationException("Reveal the patches before applying one.");
        var selected = _candidates.SingleOrDefault(c => c.Label == label);
        if (selected is not { CanApply: true }) throw new InvalidOperationException("No implementation to apply.");
        if (Interlocked.Exchange(ref _applying, 1) != 0) throw new InvalidOperationException("A patch was already selected.");
        try
        {
            await GitWorkspace.AdoptAsync(_repository, _head, selected.Diff, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Volatile.Write(ref _applying, 0);
            throw;
        }
    }
}
