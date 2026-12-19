"""The pull request description check (eng/check_pr_description.py)."""
import pathlib
import sys
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).parents[1]))

from check_pr_description import changed_lines, check, has_table, ui_files, visible_text  # noqa: E402

TEMPLATE = """## Summary

Fixes the thing.

## Screenshots

<!-- Required for visible changes. ![example](https://example.com/x.png) -->

- [ ] No visible UI change

## Test Plan

- [x] `./eng/Test-WinUIHeadless.ps1 -Configuration Release`
"""

DIFF = """diff --git a/plugins/TypeWhisper.Plugin.Xai/XaiPlugin.cs b/plugins/TypeWhisper.Plugin.Xai/XaiPlugin.cs
index 1111111..2222222 100644
--- a/plugins/TypeWhisper.Plugin.Xai/XaiPlugin.cs
+++ b/plugins/TypeWhisper.Plugin.Xai/XaiPlugin.cs
@@ -10 +10 @@ public sealed class XaiPlugin
-    private const string Endpoint = "https://api.x.ai/v1/old";
+    private const string Endpoint = "https://api.x.ai/v1/new";
diff --git a/plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs b/plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs
index 3333333..4444444 100644
--- a/plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs
+++ b/plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs
@@ -80,0 +81,2 @@ public sealed class GroqPlugin
+            Loc?.GetString("Settings.Turbo") ?? "Use the turbo model",
+            // a comment that mentions Loc.T(
diff --git a/src/TypeWhisper.WinUI/SettingsRow.cs b/src/TypeWhisper.WinUI/SettingsRow.cs
index 5555555..6666666 100644
--- a/src/TypeWhisper.WinUI/SettingsRow.cs
+++ b/src/TypeWhisper.WinUI/SettingsRow.cs
@@ -12 +12 @@ internal sealed class SettingsRow
-        Margin = new Thickness(0, 4, 0, 0);
+        title.Margin = new Thickness(0, 8, 0, 0);
diff --git a/src/TypeWhisper.WinUI/DictationKeyHook.cs b/src/TypeWhisper.WinUI/DictationKeyHook.cs
index 7777777..8888888 100644
--- a/src/TypeWhisper.WinUI/DictationKeyHook.cs
+++ b/src/TypeWhisper.WinUI/DictationKeyHook.cs
@@ -40 +40 @@ internal sealed class DictationKeyHook
-                if (consume) return (IntPtr)1;
+                if (consume && !_disposed) return (IntPtr)1;
diff --git a/src/TypeWhisper.Core/Services/HistoryService.cs b/src/TypeWhisper.Core/Services/HistoryService.cs
index 9999999..aaaaaaa 100644
--- a/src/TypeWhisper.Core/Services/HistoryService.cs
+++ b/src/TypeWhisper.Core/Services/HistoryService.cs
@@ -5 +5 @@ public sealed class HistoryService
-        entry.Title = record.Title;
+        entry.Title = record.Name;
diff --git a/src/TypeWhisper.WinUI/OldBadge.cs b/src/TypeWhisper.WinUI/OldBadge.cs
deleted file mode 100644
index bbbbbbb..0000000
--- a/src/TypeWhisper.WinUI/OldBadge.cs
+++ /dev/null
@@ -1,3 +0,0 @@
-internal sealed class OldBadge
-{ public TextBlock Create() => new TextBlock(); }
-}
"""


class TitleTests(unittest.TestCase):
    def problems(self, title):
        return [name for name, _ in check(title, TEMPLATE, [], {})[0]]

    def test_categories(self):
        for title in ("(feature) Add a thing", "(bug) Fix a thing", "(perf) Speed up a thing", "(chore) Bump X"):
            self.assertNotIn("Title needs a category", self.problems(title), title)
        for title in ("Add a thing", "(Feature) Add a thing", "(fix) Fix a thing", "(bug)Fix a thing", "feat: thing"):
            self.assertIn("Title needs a category", self.problems(title), title)


class UIFileTests(unittest.TestCase):
    def test_paths(self):
        lines = changed_lines(DIFF)
        paths = [
            "src/TypeWhisper.WinUI/SettingsWindow.xaml",
            "src/TypeWhisper.WinUI/Assets/PluginLogos/groq.png",
            "src/TypeWhisper.Core/Localization/de.json",
            "plugins/TypeWhisper.Plugin.Groq/Localization/en.json",
            "assets/icon.ico",
            "plugins/TypeWhisper.Plugin.Xai/XaiPlugin.cs",
            "plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs",
            "src/TypeWhisper.WinUI/SettingsRow.cs",
            "src/TypeWhisper.WinUI/DictationKeyHook.cs",
            "src/TypeWhisper.Core/Services/HistoryService.cs",
            "src/TypeWhisper.WinUI/OldBadge.cs",
            "plugins/TypeWhisper.Plugin.Groq/Tests/Localization/en.json",
            "plugins/TypeWhisper.Plugin.GraniteSpeech/Scripts/icon.png",
            "tests/TypeWhisper.Presentation.Tests/Fixtures/shot.png",
            "src/TypeWhisper.Presentation/EscapeCancellationTest.cs",
            "docs/screenshots/whats-new/settings.png",
            "eng/check_pr_description.py",
        ]
        self.assertEqual(ui_files(paths, lines), [
            "src/TypeWhisper.WinUI/SettingsWindow.xaml",
            "src/TypeWhisper.WinUI/Assets/PluginLogos/groq.png",
            "src/TypeWhisper.Core/Localization/de.json",
            "plugins/TypeWhisper.Plugin.Groq/Localization/en.json",
            "assets/icon.ico",
            "plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs",
            "src/TypeWhisper.WinUI/SettingsRow.cs",
            "src/TypeWhisper.WinUI/OldBadge.cs",
        ])

    def test_interface_text_counts_outside_winui(self):
        lines = {"src/TypeWhisper.Core/Services/ExportService.cs": ['return Loc.T("Export failed.");']}
        self.assertEqual(ui_files(list(lines), lines), list(lines))

    def test_initializer_entries_count(self):
        lines = {"src/TypeWhisper.WinUI/SettingsHelp.cs": ["FontSize = 18,"],
                 "src/TypeWhisper.WinUI/SettingsRow.cs": ['var title = new() { Foreground = muted, Text = name };']}
        self.assertEqual(ui_files(list(lines), lines), list(lines))

    def test_urls_do_not_hide_interface_text(self):
        diff = ("diff --git a/src/TypeWhisper.Core/Help.cs b/src/TypeWhisper.Core/Help.cs\n--- a/src/TypeWhisper.Core/Help.cs\n"
                "+++ b/src/TypeWhisper.Core/Help.cs\n@@ -1 +1 @@\n"
                '+        Link("https://typewhisper.com/help", Loc.T("Help"));\n')
        lines = changed_lines(diff)
        self.assertEqual(ui_files(list(lines), lines), ["src/TypeWhisper.Core/Help.cs"])

    def test_values_below_their_property_or_call_count(self):
        diff = ("diff --git a/src/TypeWhisper.WinUI/SettingsHelp.cs b/src/TypeWhisper.WinUI/SettingsHelp.cs\n"
                "--- a/src/TypeWhisper.WinUI/SettingsHelp.cs\n+++ b/src/TypeWhisper.WinUI/SettingsHelp.cs\n"
                "@@ -11,2 +11,2 @@\n             FontSize =\n-                14,\n+                18,\n"
                "diff --git a/src/TypeWhisper.Core/Export.cs b/src/TypeWhisper.Core/Export.cs\n"
                "--- a/src/TypeWhisper.Core/Export.cs\n+++ b/src/TypeWhisper.Core/Export.cs\n"
                "@@ -4,2 +4,2 @@\n         var message = Loc.T(\n-            \"Export failed.\");\n+            \"Could not export.\");\n"
                "diff --git a/src/TypeWhisper.Core/Limits.cs b/src/TypeWhisper.Core/Limits.cs\n"
                "--- a/src/TypeWhisper.Core/Limits.cs\n+++ b/src/TypeWhisper.Core/Limits.cs\n"
                "@@ -2,2 +2,2 @@\n     internal const int MaxEntries =\n-        100;\n+        200;\n")
        lines = changed_lines(diff)
        self.assertEqual(lines["src/TypeWhisper.WinUI/SettingsHelp.cs"], ["FontSize = 14,", "FontSize = 18,"])
        self.assertEqual(ui_files(list(lines), lines), ["src/TypeWhisper.WinUI/SettingsHelp.cs", "src/TypeWhisper.Core/Export.cs"])

    def test_paths_with_spaces(self):
        diff = ("diff --git a/src/TypeWhisper.WinUI/Help Pages.cs b/src/TypeWhisper.WinUI/Help Pages.cs\n"
                "--- a/src/TypeWhisper.WinUI/Help Pages.cs\t\n+++ b/src/TypeWhisper.WinUI/Help Pages.cs\t\n"
                '@@ -1 +1 @@\n-        Loc.T("Help");\n+        Loc.T("Get help");\n')
        lines = changed_lines(diff)
        self.assertEqual(ui_files(["src/TypeWhisper.WinUI/Help Pages.cs"], lines), ["src/TypeWhisper.WinUI/Help Pages.cs"])

    def test_comparisons_are_no_layout(self):
        lines = {"src/TypeWhisper.WinUI/OverlayLayout.cs": ["if (window.Width == width) return;", "&& Height == height,"]}
        self.assertEqual(ui_files(list(lines), lines), [])

    def test_changed_lines_skip_comments_and_keep_deleted_files(self):
        lines = changed_lines(DIFF)
        self.assertEqual(lines["plugins/TypeWhisper.Plugin.Groq/GroqPlugin.cs"],
                         ['Loc?.GetString("Settings.Turbo") ?? "Use the turbo model",'])
        self.assertEqual(lines["src/TypeWhisper.WinUI/OldBadge.cs"],
                         ["internal sealed class OldBadge", "{ public TextBlock Create() => new TextBlock(); }", "}"])


class DescriptionTests(unittest.TestCase):
    VIEW = ["src/TypeWhisper.WinUI/SettingsWindow.xaml"]

    def problems(self, title, body, paths=()):
        return [name for name, _ in check(title, body, list(paths), {})[0]]

    def test_visible_change_needs_media(self):
        self.assertEqual(self.problems("(feature) New settings", TEMPLATE, self.VIEW), ["Screenshots missing"])

    def test_media_kinds(self):
        for media in ("![Settings](https://github.com/user-attachments/assets/0f6c1d4e-aaaa-bbbb-cccc-ddddeeeeffff)",
                      '<img width="600" alt="Settings" src="https://github.com/user-attachments/assets/abc">',
                      "https://github.com/user-attachments/assets/0f6c1d4e-aaaa-bbbb-cccc-ddddeeeeffff",
                      "<video src=\"https://example.com/clip.mp4\"></video>"):
            body = TEMPLATE.replace("Fixes the thing.", f"Fixes the thing.\n\n{media}")
            self.assertEqual(self.problems("(feature) New settings", body, self.VIEW), [], media)

    def test_opt_out(self):
        body = TEMPLATE.replace("- [ ] No visible UI change", "- [x] No visible UI change")
        table = "\n| Metric | main | PR |\n| --- | --- | --- |\n| Rebuilt rows | 300 | 1 |\n"
        self.assertEqual(self.problems("(perf) Faster rows", body + table, self.VIEW), [])

    def test_comments_do_not_count(self):
        body = TEMPLATE + "\n<!-- - [x] No visible UI change -->\n<!-- | a | b |\n| --- | --- |\n| 1 | 2 | -->\n"
        self.assertNotIn("https://example.com/x.png", visible_text(body))
        self.assertEqual(self.problems("(perf) Faster rows", body, self.VIEW),
                         ["Screenshots missing", "Measurement table missing"])

    def test_no_visible_change_needs_nothing(self):
        self.assertEqual(self.problems("(bug) Fix a race", TEMPLATE, ["src/TypeWhisper.Core/Services/HistoryService.cs"]), [])

    def test_perf_needs_a_table(self):
        self.assertEqual(self.problems("(perf) Faster launch", TEMPLATE), ["Measurement table missing"])
        body = TEMPLATE + "\n| Metric | main | PR |\n|:---|---:|---:|\n| CPU | 10 ms | 5 ms |\n"
        self.assertEqual(self.problems("(perf) Faster launch", body), [])

    def test_table_detection(self):
        self.assertTrue(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| CPU | 10 ms | 5 ms |"))
        self.assertTrue(has_table("Metric | main | PR\n--- | --- | ---\nCPU | 10 ms | 8 ms"))
        # Both revisions need a measurement; a single number or a version name is no comparison.
        self.assertFalse(has_table("Metric | main\n--- | ---\nCPU | 10 ms"))
        self.assertFalse(has_table("| Plugin | Notes |\n| --- | --- |\n| Groq | moved to the v2 API |"))
        # Digits in the metric's name are no measurement.
        self.assertFalse(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| p95 latency | 120 ms | not measured |"))
        self.assertTrue(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| p95 latency | 120 ms | 90 ms |"))
        # A table without a label column needs no extra column.
        self.assertTrue(has_table("| main latency (ms) | PR latency (ms) |\n| --- | --- |\n| 120 | 90 |"))
        self.assertTrue(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| Delta | ~0.5 s | -12 % |"))
        # Inline code and bold around a measurement do not hide it.
        self.assertTrue(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| CPU | `10 ms` | **5 ms** |"))
        self.assertFalse(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| `p95 latency` | **120 ms** | _not measured_ |"))
        # A row without pipes still belongs to the table; a blank line ends it.
        self.assertTrue(has_table("| Metric | main | PR |\n| --- | --- | --- |\nWarmup\nCPU | 10 ms | 8 ms"))
        self.assertFalse(has_table("| Metric | main | PR |\n| --- | --- | --- |\n\nWe saved 10 ms."))
        # A header without measurements, a single column, or a lone delimiter is no measurement table.
        self.assertFalse(has_table("| Metric | main | PR |\n| --- | --- | --- |"))
        self.assertFalse(has_table("| Metric | main | PR |\n| --- | --- | --- |\n| CPU | faster | slower |"))
        self.assertFalse(has_table("| CPU |\n| --- |\n| 10 ms |"))
        # A list item starts a new block, so its numbers are outside the table.
        self.assertFalse(has_table("| a | b |\n| --- | --- |\n- Measured on 10 ms"))
        self.assertFalse(has_table("| a | b |\n| --- | --- |\n2. Ran 10 launches"))
        self.assertFalse(has_table("a | b\n\n| --- |"))


if __name__ == "__main__":
    unittest.main()
