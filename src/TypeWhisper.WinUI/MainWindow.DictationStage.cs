using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The blue dictation view, one of the styles of the recording overlay.
public sealed partial class MainWindow
{
    private DictationStageWindow? _stage, _stagePreview;

    private bool ShowsStage => _overlayMode == OverlayMode.Stage;

    private void ShowDictationStage(bool transcript)
    {
        _liveOverlay?.HidePreview();
        _stage ??= new DictationStageWindow(new()
        {
            State = () => _dictation.OverlayState,
            Level = () => _dictation.IsRecording ? _dictation.CurrentLevel : 0,
            Text = () => _dictation.LivePreviewText,
            Workflows = () => new(_dictation.WorkflowChoice.ChosenId is null ? _dictation.WorkflowNameAtStart : _dictation.WorkflowChoice.StartName,
                StageWorkflows(_dictation.WorkflowChoice.Workflows), _dictation.WorkflowChoice.ChosenId),
            ChooseWorkflow = id => _dictation.ChooseWorkflow(id),
            EscapeCancels = () => EscapeCancelTarget is not null,
            Stop = FinishDictationFromTray,
            Cancel = () => CanCancelProcessing ? async () => await CancelProcessingAsync() : null
        });
        UpdateStage(_stage, transcript);
    }

    private void UpdateStage(DictationStageWindow stage, bool transcript) => stage.Update(transcript, OverlayPreferences.LiveTranscriptionFontSize, (width, height) =>
    {
        var area = ResolveOverlayDisplayArea();
        return PlaceAtIcon(area, width, height, NativeWindowAppearance.Scale(area));
    });

    private void HideDictationDisplay()
    {
        _liveOverlay?.HidePreview();
        _stage?.Hide();
    }

    // The corner of the view for what appears beside it, such as notices.
    private OverlayPreferences DisplayPreferences()
    {
        if (!ShowsStage) return OverlayPreferences;
        var area = ResolveOverlayDisplayArea();
        var place = PlaceAtIcon(area, 2, 2, 1);
        var (left, top) = (place.X < area.OuterBounds.X + area.OuterBounds.Width / 2, place.Y < area.OuterBounds.Y + area.OuterBounds.Height / 2);
        return OverlayPreferences with { Anchor = top ? left ? OverlayAnchor.TopLeft : OverlayAnchor.TopRight : left ? OverlayAnchor.BottomLeft : OverlayAnchor.BottomRight };
    }

    // A dictation that never ends, for the settings page.
    private void ShowStagePreview()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string? chosen = null;
        _stagePreview ??= new DictationStageWindow(new()
        {
            State = () => new(DictationPhase.Recording, clock.Elapsed, "", ""),
            Level = () => SampleLevel(clock.Elapsed.TotalSeconds),
            Text = () => Loc.T("This is where your words appear while you speak."),
            Workflows = () => new(null, _previewWorkflows, chosen),
            ChooseWorkflow = id => chosen = id,
            EscapeCancels = () => true,
            Stop = () => { HideOverlayPreview(); UpdateOverlayControls(); },
            Cancel = () => null
        });
        _previewWorkflows = PreviewWorkflows();
        UpdateStage(_stagePreview, _transcriptPreviewEnabled);
    }

    private IReadOnlyList<StageWorkflow> _previewWorkflows = [];

    // The user's own workflows, so the sample looks like a dictation. An unreadable list is reported on its page.
    private static IReadOnlyList<StageWorkflow> PreviewWorkflows()
    {
        try { return StageWorkflows(new ManualWorkflowStore(WinUIProfile.DataPath("workflows.json")).Read().Where(workflow => workflow.IsEnabled)); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return []; }
    }

    private static StageWorkflow[] StageWorkflows(IEnumerable<TypeWhisper.Core.Models.Workflow> workflows) => workflows.Select(workflow => new StageWorkflow(workflow.Id, workflow.Name)).ToArray();

    // Words of different length and loudness with short pauses between them.
    private static float SampleLevel(double seconds)
    {
        var word = Math.Abs(Math.Sin(seconds * 5.1) * Math.Sin(seconds * 2.3 + 1));
        var sound = 0.65 + 0.35 * Math.Sin(seconds * 31);
        return (float)(0.004 + 0.13 * word * word * sound);
    }

    private bool OverlayPreviewVisible => _overlay?.IsPreviewVisible == true || _stagePreview?.IsShown == true;
}
