using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

public sealed partial class SetupWizard
{
    private LexiconAppImportDialog? _appImportFlow;
    private Task? _appImportTask;
    private TextBlock? _appImportStatus;
    private bool _importsClosing;

    internal Task ShutdownImportAsync()
    {
        _importsClosing = true;
        _appImportFlow?.Cancel();
        return _appImportTask ?? Task.CompletedTask;
    }

    private void StartAppImport()
    {
        if (_closing || _importsClosing || _appImportTask is { IsCompleted: false }) return;
        // Presence only preselects a source; reading requires confirmation in the dialog.
        var app = new[] { LexiconImportApp.WisprFlow, LexiconImportApp.Handy }
            .FirstOrDefault(source => File.Exists(LexiconAppImport.DefaultPath(source)));
        _appImportTask = RunAppImportAsync(app);
    }

    private async Task RunAppImportAsync(LexiconImportApp app)
    {
        void Report(string message)
        {
            if (_appImportStatus is not null && !_closing)
            {
                _appImportStatus.Text = message;
                _appImportStatus.Visibility = Visibility.Visible;
            }
        }
        _appImportFlow = new(this, Report);
        try
        {
            var result = await _appImportFlow.ShowAsync(false, app, chooseDestination: true);
            if (!_closing && !_importsClosing) Report(result ?? Loc.T("Import canceled. Nothing was changed."));
        }
        finally { _appImportFlow = null; }
    }
}
