#!/usr/bin/env python3
"""Check a pull request's title and description against "Pull requests" in TESTING_GUIDE.md.

    PR_TITLE=... PR_BODY=... check_pr_description.py [--base HEAD^1] [--summary FILE]

The workflow sets PR_TITLE and PR_BODY from the event and checks out the merge commit, whose
first parent is the base branch, so `git diff --base HEAD` holds the pull request's changes.

- The title starts with its category: (feature), (bug), (perf) or (chore).
- A pull request that changes something visible has a screenshot or a clip in its
  description, unless "- [x] No visible UI change" is ticked. Visible changes are XAML files,
  images and fonts the app or a plugin ships, the app's and the plugins' Localization catalogs,
  changed C# lines in shipped code that hold interface text (Loc.T, Loc.GetString), and
  changed lines that build WinUI controls in the WinUI and ModuleKit projects.
- A (perf) pull request has a measurement table in its description.

The same rules as in the macOS app. HTML comments do not count for any rule.
"""
from __future__ import annotations

import argparse
import os
import re
import subprocess
import sys

CATEGORIES = ("feature", "bug", "perf", "chore")
TITLE = re.compile(r"^\((?:" + "|".join(CATEGORIES) + r")\) \S")

HTML_COMMENT = re.compile(r"<!--.*?-->", re.S)
MEDIA = (
    re.compile(r"!\[[^\]]*\]\(\s*\S+?\s*\)"),
    re.compile(r"<(?:img|video)\b", re.I),
    re.compile(r"https://github\.com/user-attachments/assets/[0-9A-Za-z-]+"),
    re.compile(r"https://(?:private-)?user-images\.githubusercontent\.com/\S+"),
)
NO_UI_CHANGE = re.compile(r"^\s*[-*]\s*\[[xX]\]\s*No visible UI change\b", re.M)
# A measurement cell starts with its number ("120 ms", "~0.5 s", "-12 %"), also in code or
# bold ("`120 ms`", "**90 ms**"); a label such as "p95 latency" does not.
MEASUREMENT = re.compile(r"^[~≈<>±+\-−]?\s*\d")
LIST_ITEM = re.compile(r" {0,3}(?:[-*+]|\d{1,9}[.)])\s")

SHIPPED = re.compile(r"^(?:src|plugins|assets)/")
NOT_SHIPPED = re.compile(r"(?:^|/)[^/]*Tests?(?:/|\.cs$)|(?:^|/)(?:tests|Scripts|docs)/")
UI_RESOURCES = re.compile(r"(?:\.xaml$|(?:^|/)Localization/[^/]+\.json$|\.(?:png|ico|svg|jpe?g|gif|ttf|otf)$)", re.I)
# Interface text anywhere in shipped code: the app's catalog and the plugins' localized strings.
UI_TEXT = re.compile(r"\bLoc\??\.(?:T|Mark|GetString)\s*\(")
# Projects that build WinUI controls in code.
UI_CODE_FOLDERS = ("src/TypeWhisper.WinUI/", "src/TypeWhisper.ModuleKit/")
UI_CODE = re.compile(
    r"\bnew\s+(?:TextBlock|TextBox|PasswordBox|RichTextBlock|Button|HyperlinkButton|ToggleButton|ToggleSwitch|"
    r"CheckBox|RadioButton|ComboBox|ComboBoxItem|ListView|GridView|ItemsRepeater|Slider|ProgressBar|ProgressRing|"
    r"InfoBar|InfoBadge|ContentDialog|Flyout|MenuFlyout|MenuFlyoutItem|ToolTip|TeachingTip|Expander|NumberBox|"
    r"FontIcon|SymbolIcon|ImageIcon|Image|Border|Grid|StackPanel|ScrollViewer|Run|Hyperlink|ChoicePicker)\b"
    # Member assignments and object initializer entries (`FontSize = 18,`), not comparisons.
    r"|(?:^|[.{,]\s*)(?:Text|Content|Header|PlaceholderText|Title|Glyph|Foreground|Background|FontSize|FontWeight|Padding|"
    r"Margin|Width|Height|MinWidth|MaxWidth|CornerRadius|Visibility)\s*=(?!=)"
    r"|\bAutomationProperties\.SetName\s*\(|\bToolTipService\.SetToolTip\s*\("
)


def visible_text(body):
    """The description without HTML comments."""
    return HTML_COMMENT.sub("", body or "")


def has_media(text):
    return any(pattern.search(text) for pattern in MEDIA)


def has_table(text):
    """A Markdown table with a row that has two measurement cells, for main and the PR."""
    lines = text.splitlines()
    for index in range(1, len(lines)):
        delimiter = lines[index].strip()
        if not ("|" in lines[index - 1] and "---" in delimiter and set(delimiter) <= set("|:- \t")):
            continue
        if len([cell for cell in delimiter.strip("|").split("|") if cell.strip()]) < 2:
            continue
        # As in GitHub Markdown, a row needs no pipes; a blank line or a new block such as a
        # heading, quote, code fence or list item ends the table.
        for row in lines[index + 1:]:
            if not row.strip() or row.lstrip().startswith(("#", ">", "```", "~~~")) or LIST_ITEM.match(row):
                break
            if len([cell for cell in row.strip().strip("|").split("|") if MEASUREMENT.match(cell.strip().lstrip("`*_ "))]) >= 2:
                return True
    return False


def changed_lines(diff):
    """Added and removed lines per file from `git diff -U1` output, without comment-only lines.

    A line is not cut at `//`, which also starts URLs in string literals. A changed line whose
    unchanged predecessor ends with `=` or `(`, such as a new value below `FontSize =`, is joined
    to that predecessor so the property or call it belongs to still counts.
    """
    result = {}
    current = old = None
    in_header = False
    before = ""
    for line in diff.splitlines():
        if line.startswith("diff --git "):
            current = old = None
            in_header = True
        elif in_header and line.startswith("--- "):
            # Git ends a header path that contains a space with a tab.
            old = line[6:].split("\t", 1)[0] if line.startswith("--- a/") else None
        elif in_header and line.startswith("+++ "):
            # A deleted file has no new path; its removed lines still count.
            current = line[6:].split("\t", 1)[0] if line.startswith("+++ b/") else old
        elif line.startswith("@@"):
            in_header = False
            before = ""
        elif current and not in_header and line[:1] == " ":
            before = line[1:].strip()
        elif current and not in_header and line[:1] in ("+", "-"):
            code = line[1:].strip()
            if code and not code.startswith(("//", "/*", "*")):
                if before.endswith(("=", "(")) and not before.startswith(("//", "/*", "*")):
                    code = before + " " + code
                result.setdefault(current, []).append(code)
    return result


def ui_files(paths, lines_by_file):
    """The changed paths that show up in the interface."""
    found = []
    for path in paths:
        if not SHIPPED.search(path) or NOT_SHIPPED.search(path):
            continue
        if UI_RESOURCES.search(path):
            found.append(path)
        elif path.endswith(".cs"):
            ui_code = path.startswith(UI_CODE_FOLDERS)
            if any(UI_TEXT.search(line) or ui_code and UI_CODE.search(line) for line in lines_by_file.get(path, ())):
                found.append(path)
    return found


def check(title, body, paths, lines_by_file):
    """Problems as (title, message) pairs, and notes for the summary."""
    problems = []
    notes = []
    text = visible_text(body)

    if not TITLE.match(title or ""):
        problems.append(("Title needs a category", "Start the title with (feature), (bug), (perf) or (chore) and a "
                         "space, for example \"(bug) Keep the overlay on the active screen\"."))

    visible = ui_files(paths, lines_by_file)
    if visible:
        shown = ", ".join(visible[:8]) + (f" and {len(visible) - 8} more" if len(visible) > 8 else "")
        if NO_UI_CHANGE.search(text):
            notes.append(f"Visible files changed ({shown}); the description says there is no visible UI change.")
        elif has_media(text):
            notes.append(f"Visible files changed ({shown}); the description has screenshots or a clip.")
        else:
            problems.append(("Screenshots missing", f"This pull request changes visible files ({shown}). Add "
                             "screenshots of the final interface in English, and a short clip for changes in "
                             "motion, or tick \"- [x] No visible UI change\" in the description."))

    if (title or "").startswith("(perf)"):
        if has_table(text):
            notes.append("The (perf) description has a measurement table.")
        else:
            problems.append(("Measurement table missing", "A (perf) pull request needs a Markdown table with the "
                             "measured metric for main and this pull request, and how it was measured."))
    return problems, notes


def git(*arguments):
    # Without quotePath, Git quotes non-ASCII paths in both the name list and the patch headers.
    return subprocess.run(["git", "-c", "core.quotePath=false", *arguments], check=True, capture_output=True, text=True, encoding="utf-8").stdout


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base", default="HEAD^1", help="the base commit to diff against (default: HEAD^1)")
    parser.add_argument("--summary", help="append a Markdown summary to this file")
    args = parser.parse_args(argv)

    paths = [path for path in git("diff", "--name-only", "--no-renames", args.base, "HEAD").splitlines() if path]
    lines_by_file = changed_lines(git("diff", "-U1", "--no-color", "--no-renames", args.base, "HEAD", "--", "*.cs"))
    problems, notes = check(os.environ.get("PR_TITLE", ""), os.environ.get("PR_BODY", ""), paths, lines_by_file)

    for title, message in problems:
        print(f"::error title={title}::{message}")
    for note in notes:
        print(note)
    if args.summary:
        with open(args.summary, "a", encoding="utf-8") as summary:
            summary.write("### Pull request description\n\n")
            summary.writelines(f"- **{title}:** {message}\n" for title, message in problems)
            summary.writelines(f"- {note}\n" for note in notes)
            if not problems and not notes:
                summary.write("- Title and description follow the rules.\n")
    if not problems:
        print("The title and description follow the rules in TESTING_GUIDE.md.")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
