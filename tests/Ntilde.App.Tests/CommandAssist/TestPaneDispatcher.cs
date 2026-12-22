namespace Ntilde.Tests.CommandAssist;

/// <summary>
/// The pane dispatcher's stand-in: queues what the controller dispatches instead of running it on
/// whatever thread finished the ranking pass, and hands it to the test at the next <see cref="Drain"/>.
/// </summary>
/// <remarks>
/// <para>
/// Omitting <c>dispatch</c> leaves the controller on its <c>action => action()</c> default, which is
/// not what the App does: <c>TerminalPane</c> passes a dispatch that posts to the pane thread, so in
/// production <c>ApplyRefreshOutcome</c> and every selection read are the same thread and cannot
/// interleave. Inline meant the publish ran on the pass's threadpool thread while the test thread read
/// the results - a race the harness invented rather than modelled.
/// </para>
/// <para>
/// It bit twice. First as a rare CI failure in
/// <c>AcceptReplacesTypedQuery_IsTrueOnlyForExplicitHistorySearch</c>, whose <c>Suggestions.Count > 0</c>
/// wait is satisfied by the rows already on screen from the preceding <c>ToggleAssist</c>: the test
/// walked on into the accept while a Search pass was mid-publish, and <c>ApplyRefreshOutcome</c> clears
/// the list before it refills it, so an accept landing between the two saw no rows and refused. Then as
/// <c>TypingInHistorySearch_ResetsTheSelectionToTheTopRow</c>, whose wait on the query and the row count
/// returned before the same publish had reached <c>TopSuggestionText</c>. Under stress the window also
/// throws outright, from the check-then-index in <c>GetSelectedSuggestion</c>.
/// </para>
/// <para>
/// Fixed here rather than by lengthening or widening any one wait, because the race is available to
/// every test that polls a controller. Keep the reads on the test's own flow: anything that adds a new
/// await point should drain, including a test that asserts nothing appeared - undrained, that one
/// passes without having looked.
/// </para>
/// </remarks>
internal sealed class TestPaneDispatcher
{
    private readonly object _gate = new();
    private readonly Queue<Action> _pending = new();

    public void Post(Action action)
    {
        lock (_gate)
        {
            _pending.Enqueue(action);
        }
    }

    /// <summary>Runs everything queued so far on the calling thread.</summary>
    public void Drain()
    {
        while (true)
        {
            Action next;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    return;
                }

                next = _pending.Dequeue();
            }

            next();
        }
    }
}
