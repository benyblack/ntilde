using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Ntilde.Arena;
using Ntilde.Shell;
using Ntilde.Shell.Theming;

namespace Ntilde.Views.Arena;

internal sealed partial class AgentArenaWindow
{
    private ArenaCandidate? SelectedCandidate =>
        _review is { } review && CandidateList.SelectedIndex is var index &&
        index >= 0 && index < review.Candidates.Count
            ? review.Candidates[index]
            : null;

    private void RenderReview(string? selectedLabel)
    {
        if (_review is not { } review) return;
        var candidates = review.Candidates;
        CandidateList.ItemsSource = candidates.Select(candidate => CandidateTitle(review, candidate)).ToArray();
        int selectedIndex = selectedLabel is null
            ? -1
            : Array.FindIndex(candidates.ToArray(), candidate => candidate.Label == selectedLabel);
        CandidateList.SelectedIndex = selectedIndex;

        string[] testsPassingOnBaseline = review.Checks
            .Where(check => check.Target == "Base" && check.Suite != "Original" && check.Outcome == "Pass")
            .Select(check => check.Suite)
            .ToArray();
        string[] patchTestsPassingOnBaseline = testsPassingOnBaseline.Where(suite => suite != "Referee").ToArray();
        var baselineHints = new List<string>(2);
        if (testsPassingOnBaseline.Contains("Referee"))
            baselineHints.Add("The baseline passed the referee tests.");
        if (patchTestsPassingOnBaseline.Length == 1)
            baselineHints.Add($"The baseline passed with tests from Patch {patchTestsPassingOnBaseline[0]}.");
        else if (patchTestsPassingOnBaseline.Length > 1)
            baselineHints.Add($"The baseline passed with tests from patches {string.Join(", ", patchTestsPassingOnBaseline)}.");
        BaselineHint.IsVisible = baselineHints.Count != 0;
        BaselineHint.Text = string.Join(" ", baselineHints);

        Matrix.Children.Clear();
        Matrix.ColumnDefinitions.Clear();
        Matrix.RowDefinitions.Clear();

        string[] targets = ["Base", .. candidates.Select(candidate => candidate.Label)];
        List<string> suites = ["Original", .. candidates.Select(candidate => candidate.Label)];
        if (review.Checks.Any(check => check.Suite == "Referee")) suites.Add("Referee");
        Matrix.ColumnDefinitions.Add(new ColumnDefinition(90, GridUnitType.Pixel));
        for (int column = 0; column < suites.Count; column++)
            Matrix.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MinWidth = 80 });
        for (int row = 0; row <= targets.Length; row++)
            Matrix.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        AddCell(MatrixLabel("Code"), 0, 0);
        for (int column = 0; column < suites.Count; column++)
            AddCell(MatrixLabel(SuiteTitle(suites[column])), 0, column + 1);
        for (int row = 0; row < targets.Length; row++)
        {
            string target = targets[row];
            AddCell(MatrixLabel(TargetTitle(target)), row + 1, 0);
            for (int column = 0; column < suites.Count; column++)
            {
                string suite = suites[column];
                ArenaCheck? check = review.Checks.FirstOrDefault(entry => entry.Target == target && entry.Suite == suite);
                AddCell(check is null ? MatrixLabel("—") : CheckButton(check), row + 1, column + 1);
            }
        }

        ShowSelectedPatch();

        void AddCell(Control control, int row, int column)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            Matrix.Children.Add(control);
        }
    }

    private static TextBlock MatrixLabel(string label) => new()
    {
        Text = label,
        VerticalAlignment = VerticalAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(4, 0),
    };

    private Button CheckButton(ArenaCheck check)
    {
        var button = new Button
        {
            Content = check.Outcome,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            MinWidth = 72,
        };
        string key = check.Outcome switch
        {
            "Pass" => ThemeKeys.Success,
            "Fail" or "Error" => ThemeKeys.Error,
            "Timeout" => ThemeKeys.Warning,
            _ => ThemeKeys.Fg2,
        };
        if (Application.Current?.FindResource(key) is IBrush brush) button.Foreground = brush;
        AutomationProperties.SetName(button, $"{TargetTitle(check.Target)}, {SuiteTitle(check.Suite)}: {check.Outcome}");
        button.Click += (_, _) => ShowCheck(check);
        return button;
    }

    private void ShowCheck(ArenaCheck check)
    {
        if (_review is not { } review) return;
        DetailTitle.Text = $"{TargetTitle(check.Target)} · {SuiteTitle(check.Suite)}";
        DetailBox.Text = review.IsBlind
            ? $"{check.Outcome}\n\nChoose a patch and reveal identities to see detailed test output."
            : $"{check.Outcome}\n\n{check.Details}";
        ShowPatchButton.IsVisible = SelectedCandidate is not null;
    }

    private void ShowSelectedPatch()
    {
        if (_review is not { } review) return;
        ShowPatchButton.IsVisible = false;
        if (SelectedCandidate is not { } candidate)
        {
            DetailTitle.Text = "Patch preview";
            DetailBox.Text = "Select a patch to inspect its changes.";
        }
        else
        {
            DetailTitle.Text = CandidateTitle(review, candidate);
            DetailBox.Text = PatchText(review, candidate);
        }
        RefreshReviewActions();
    }

    private static string PatchText(ArenaReview review, ArenaCandidate candidate)
    {
        string patch = string.IsNullOrWhiteSpace(candidate.Diff) ? "No patch available." : candidate.Diff;
        return !review.IsBlind && !string.IsNullOrWhiteSpace(candidate.Error)
            ? $"{candidate.Error}\n\n{patch}"
            : patch;
    }

    private void RefreshReviewActions()
    {
        ArenaReview? review = _review;
        ArenaCandidate? selected = SelectedCandidate;
        bool hasPatch = review is not null && review.Candidates.Any(candidate => candidate.CanApply);
        ChooseButton.IsVisible = review is { Choice: null } && selected is { CanApply: true };
        ChooseButton.Content = review?.IsBlind == true
            ? $"Choose {selected?.Label} and reveal"
            : $"Choose {selected?.Label}";
        ChooseButton.IsEnabled = _operation is null;
        ApplyButton.IsVisible = review is { IsBlind: false, Choice: not null } &&
            selected is { CanApply: true } && !_applied;
        ApplyButton.IsEnabled = EditButton.IsEnabled = _operation is null;

        if (review is not null && ReviewPane.IsVisible)
        {
            FooterHint.Text = !hasPatch
                ? "No implementation patch is available to apply."
                : review.Choice is { } choice
                    ? $"Your choice: Patch {choice}."
                    : review.IsBlind
                        ? "Agent names and test output are hidden until you choose."
                        : "Choose a patch before applying it.";
        }
    }

    private void ChoosePatch()
    {
        if (_operation is not null || _review is not { Choice: null } review ||
            SelectedCandidate is not { CanApply: true } candidate) return;
        review.Reveal(candidate.Label);
        RenderReview(candidate.Label);
    }

    private void ConfirmApply()
    {
        if (_operation is not null || _applied || _review is not { IsBlind: false, Choice: not null } review ||
            SelectedCandidate is not { CanApply: true } candidate)
            return;

        string[] warnings = review.Checks
            .Where(check => check.Target == candidate.Label && check.Outcome != "Pass")
            .Select(check => $"{SuiteTitle(check.Suite)}: {check.Outcome}")
            .ToArray();
        string message = $"Apply Patch {candidate.Label} to {RepositoryBox.Text}? The changes will be left uncommitted.";
        if (warnings.Length != 0) message += $"\nReview these outcomes: {string.Join(", ", warnings)}.";
        AskForConfirmation(message, "Apply patch", () => ApplyAsync(review, candidate.Label));
    }

    private async Task ApplyAsync(ArenaReview review, string label)
    {
        if (_closed || _applied || _operation is not null || _review != review) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        RefreshReviewActions();
        ShowMessage($"Applying Patch {label}…");
        try
        {
            await Task.Run(() => _apply(review, label, operation.Token), operation.Token);
            _applied = true;
            if (!_closed) ShowMessage($"Patch {label} applied. Review the uncommitted changes in your terminal.");
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            if (!_closed) ShowMessage("Patch application was canceled.");
        }
        catch (Exception ex)
        {
            if (!_closed) ShowMessage($"Could not apply Patch {label}. {ex.Message}");
        }
        finally
        {
            if (!_applied && _closeCompletion is null) _closeAfterOperation = false;
            FinishOperation();
        }
    }

    private static string CandidateTitle(ArenaReview review, ArenaCandidate candidate)
    {
        if (review.IsBlind || candidate.Agent is not { } agent) return $"Patch {candidate.Label}";
        string name = agent switch
        {
            ArenaAgent.ClaudeCode => "Claude Code",
            ArenaAgent.Codex => "Codex",
            ArenaAgent.OpenCode => "OpenCode",
            _ => throw new ArgumentOutOfRangeException(nameof(candidate)),
        };
        return $"Patch {candidate.Label} · {name}";
    }

    private static string TargetTitle(string target) => target == "Base" ? "Baseline" : $"Patch {target}";

    private static string SuiteTitle(string suite) => suite switch
    {
        "Original" => "Original tests",
        "Referee" => "Referee",
        _ => $"With {suite} tests",
    };
}
