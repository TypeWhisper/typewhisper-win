using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TypeWhisper.WinUI;

// Host-owned branding keeps existing plugin packages compatible with the settings navigation. Engines that modules add
// bring their own icon (ModuleEngineIcons).
public sealed class PluginBrandIcon : UserControl
{
    public static readonly DependencyProperty PluginIdProperty = DependencyProperty.Register(
        nameof(PluginId), typeof(string), typeof(PluginBrandIcon),
        new PropertyMetadata(string.Empty, (sender, _) => ((PluginBrandIcon)sender).Refresh()));

    public string PluginId
    {
        get => (string)GetValue(PluginIdProperty);
        set => SetValue(PluginIdProperty, value);
    }

    internal PluginBrandIcon(string pluginId) : this() => PluginId = pluginId;

    public PluginBrandIcon()
    {
        IsHitTestVisible = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        ActualThemeChanged += (_, _) => Refresh();
        Refresh();
    }

    private void Refresh()
    {
        // A module's engine brings its own icon.
        if (ModuleEngineIcons.Create(PluginId) is { } moduleIcon)
        {
            Content = moduleIcon;
            return;
        }
        var brand = PluginId switch
        {
            "com.typewhisper.assemblyai" => "assemblyai",
            "com.typewhisper.cerebras" => "cerebras",
            "com.typewhisper.cloudflare-asr" => "cloudflare",
            "com.typewhisper.claude" => "claude",
            "com.typewhisper.voxtral" => "mistral",
            "com.typewhisper.voxtral-local" => "mistral",
            "com.typewhisper.cohere" => "cohere",
            "com.typewhisper.cohere-transcribe" => "cohere",
            "com.typewhisper.deepgram" => "deepgram",
            "com.typewhisper.elevenlabs" => "elevenlabs",
            "com.typewhisper.fireworks" => "fireworks",
            "com.typewhisper.fish-audio" => "fishaudio",
            "com.typewhisper.gemini" => "gemini",
            "com.typewhisper.gemma-local" => "gemma",
            "com.typewhisper.gigaam" => "sber",
            "com.typewhisper.gladia" => "gladia",
            "com.typewhisper.meta" => "meta",
            "com.typewhisper.microsoft-ai" => "azure",
            "com.typewhisper.linear" => "linear",
            "com.typewhisper.xai" => "xai",
            "com.typewhisper.groq" => "groq",
            "com.typewhisper.granite-speech" => "ibm",
            "com.typewhisper.github-copilot" => "github-copilot",
            LocalTranscriptionPlugin.PluginId => "nvidia",
            "com.typewhisper.openai" => "openai",
            "com.typewhisper.openrouter" => "openrouter",
            "com.typewhisper.soniox" => "soniox",
            "com.typewhisper.smallest-ai" => "smallest",
            "com.typewhisper.supertonic-tts" => "supertone",
            "com.typewhisper.reson8" => "reson8",
            "com.typewhisper.speechmatics" => "speechmatics",
            "com.typewhisper.speechify" => "speechify",
            "com.typewhisper.zoom" => "zoom",
            // Other packages of Cohere Transcribe, such as one for a different runtime, share its icon.
            _ when PluginId.StartsWith("com.typewhisper.cohere-transcribe-", StringComparison.Ordinal) => "cohere",
            _ => null
        };
        if (brand is null) { ShowFallback(); return; }
        var light = ActualTheme == ElementTheme.Light;
        var file = brand switch
        {
            "assemblyai" => light ? "assemblyai-light" : "assemblyai-dark",
            "fishaudio" => light ? "fishaudio-light" : "fishaudio-dark",
            "xai" => light ? "xai-light" : "xai-dark",
            "openai" => light ? "openai-light" : "openai-dark",
            "github-copilot" => light ? "github-copilot-light" : "github-copilot-dark",
            "openrouter" => light ? "openrouter-light" : "openrouter-dark",
            "speechmatics" => light ? "speechmatics-light" : "speechmatics-dark",
            "speechify" => light ? "speechify-light" : "speechify-dark",
            "elevenlabs" when light => "elevenlabs-light",
            _ => brand
        };
        var logo = new Image { Stretch = Stretch.Uniform };
        logo.ImageFailed += (_, _) => { if (ReferenceEquals(Content, logo)) ShowFallback(); };
        Content = logo;
        var raster = brand is "claude" or "gemini" or "soniox" or "reson8" or "supertone" or "meta";
        var uri = new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "PluginLogos", file + (raster ? ".png" : ".svg")));
        logo.Source = raster ? new BitmapImage(uri) : new SvgImageSource(uri);
    }

    private void ShowFallback() => Content = new TypeWhisperGlyph
    {
        Kind = PluginId switch { "com.typewhisper.whisper-cpp" => "chip", "com.typewhisper.script" => "terminal", "com.typewhisper.file-memory" => "file", "com.typewhisper.webhook" => "webhook",
            "com.typewhisper.local-llm-llamacpp" => "text", "com.typewhisper.filler-words" => "edit", "com.typewhisper.nemotron-diarization" => "people",
            "com.typewhisper.obsidian" => "text-file", "com.typewhisper.openai-compatible" => "drive", "com.typewhisper.authenticated-cli" => "terminal",
            "com.typewhisper.qwen3-local" or "com.typewhisper.tinyasr" => "microphone", _ => "plugin" }
    };
}
