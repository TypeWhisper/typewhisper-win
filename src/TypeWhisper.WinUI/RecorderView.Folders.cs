using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Where recordings are saved. A folder that is away, such as one on a USB stick, never costs a recording.
public sealed partial class RecorderView
{
    private const string OtherFolder = "*";
    // The folder for new recordings while it cannot be used, and the one the last recording could not be saved in.
    private string? _folderAway, _folderMissed;
    private Grid _folderStrip = null!;
    private TextBlock _folderText = null!;

    private async Task<string> SaveRecordingAsync(RecorderSpool spool)
    {
        var (path, missed) = await _folders!.SaveAsync(spool, _recordingTitle, _recorderPreferences?.Current.SeparateTracks == true);
        _folderMissed = missed;
        if (missed is not null) AppDiagnostics.Write("recorder.folder.missed");
        ShowFolder();
        return path;
    }

    private void ShowFolder()
    {
        if (!_built) return;
        var text = _folderAway is { } away ? Loc.T("“{0}” is not available. New recordings are saved in the folder of TypeWhisper until it is back.", RecorderFolders.NameOf(away))
            : _folderMissed is { } missed ? Loc.T("The last recording could not be saved in “{0}”. It is in the folder of TypeWhisper.", RecorderFolders.NameOf(missed)) : "";
        _folderStrip.Visibility = Visible(text.Length > 0);
        if (_folderText.Text == text) return;
        _folderText.Text = text;
        if (text.Length > 0) { _folderStrip.UpdateLayout(); Look.Announce(_folderText); }
    }

    private void ChooseFolder()
    {
        if (_folders is not { } folders || _picking || _libraryClosing) return;
        List<Choice> choices = [new("", Loc.T("The folder of TypeWhisper"), Loc.T("In the data of the app"))];
        foreach (var folder in folders.Listed.Where(folder => !RecorderFolders.Same(folder, folders.Default)))
            choices.Add(new(folder, RecorderFolders.NameOf(folder), folder == _folderAway ? Loc.T("Not available") : folder));
        choices.Add(new(OtherFolder, Loc.T("Another folder…"), Loc.T("Earlier recordings stay where they are and remain in the list")));
        var picker = new ChoicePicker();
        picker.Configure(Loc.T("Save recordings in"), "folder", Loc.T("Save recordings in"));
        picker.SetOptions(choices, folders.Chosen ?? "");
        picker.SelectionChanged += chosen => _ = UseFolderAsync(chosen);
        OpenBelowMore(picker);
    }

    private async Task UseFolderAsync(string folder)
    {
        if (_picking || _libraryClosing || XamlRoot is null) return;
        _picking = true;
        try
        {
            if (folder == OtherFolder)
            {
                var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId) { Title = Loc.T("Save recordings in") };
                if (await picker.PickSingleFolderAsync() is not { } picked || _libraryClosing) return;
                folder = picked.Path;
            }
            var watched = WatchedFolderProcessor.ReadInput(WinUIProfile.DataPath("watched-folder.json"));
            if (await _folders!.ChooseAsync(folder, watched) is { } refusal) { Notify(refusal); return; }
            _folderMissed = null;
            Notify(Loc.T("New recordings are saved in “{0}”.", folder.Length == 0 ? Loc.T("The folder of TypeWhisper") : RecorderFolders.NameOf(folder)));
            BeginLibraryRefresh();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("recorder.folder.choose-failed", ex);
            Notify(Loc.T("The folder could not be changed."));
        }
        finally { _picking = false; }
    }
}
