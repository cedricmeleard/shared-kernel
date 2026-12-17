#!/usr/bin/env python3
"""Generate categorized Markdown release notes from git commit history."""

from __future__ import annotations

import argparse
import re
import subprocess
import sys
from pathlib import Path

RECORD_SEP = "\x1e"
FIELD_SEP = "\x1f"

PR_MERGE_RE = re.compile(r"^Merge pull request #(\d+) from .+$")
CONVENTIONAL_RE = re.compile(r"^([a-zA-Z]+)(?:\(([^)]+)\))?(!)?:\s*(.+)$")
SEMVER_TAG_RE = re.compile(
    r"(?:\(\s*semver:(?:major|minor|patch)\s*\)|\[\s*semver:(?:major|minor|patch)\s*\]|\bsemver:(?:major|minor|patch))",
    re.IGNORECASE,
)
BREAKING_BODY_RE = re.compile(r"^BREAKING[ -]CHANGE:", re.MULTILINE)
INLINE_CODE_RE = re.compile(r"(`[^`]*`)")

SECTION_ORDER: list[tuple[str, str]] = [
    ("breaking", "### ⚠️ Breaking Changes"),
    ("feat", "### ✨ Features"),
    ("fix", "### 🐛 Bug Fixes"),
    ("perf", "### ⚡ Performance"),
    ("refactor", "### ♻️ Refactoring"),
    ("docs", "### 📚 Documentation"),
    ("test", "### 🧪 Tests"),
    ("maintenance", "### 🔧 Maintenance & CI"),
    ("other", "### 📝 Other Changes"),
]

TYPE_TO_SECTION: dict[str, str] = {
    "feat": "feat",
    "fix": "fix",
    "perf": "perf",
    "refactor": "refactor",
    "docs": "docs",
    "test": "test",
    "ci": "maintenance",
    "build": "maintenance",
    "chore": "maintenance",
    "style": "maintenance",
}


def run_git(args: list[str]) -> subprocess.CompletedProcess[str]:
    """Run a git command and return the completed process."""
    return subprocess.run(
        ["git", *args],
        check=False,
        text=True,
        capture_output=True,
    )


def resolve_valid_tag(tag: str) -> str:
    """Return the tag name if it resolves to a valid commit, otherwise empty string."""
    cleaned = tag.strip()
    if not cleaned:
        return ""
    result = run_git(["rev-parse", "--verify", "--quiet", f"{cleaned}^{{commit}}"])
    return cleaned if result.returncode == 0 else ""


def fetch_commits(rev_range: str, include_merges: bool = False) -> list[tuple[str, str, str, str]]:
    """Fetch commits as (full_sha, short_sha, subject, body) tuples."""
    cmd = ["log"]
    if not include_merges:
        cmd.append("--no-merges")
    cmd.extend(["--format=%H%x1f%h%x1f%s%x1f%b%x1e", rev_range])

    result = run_git(cmd)
    if result.returncode != 0:
        raise RuntimeError(f"git log failed for range '{rev_range}': {result.stderr.strip()}")

    commits: list[tuple[str, str, str, str]] = []
    for record in result.stdout.split(RECORD_SEP):
        record = record.strip("\n")
        if not record:
            continue
        parts = record.split(FIELD_SEP, 3)
        if len(parts) != 4:
            continue
        full_sha, short_sha, subject, body = parts
        commits.append((full_sha.strip(), short_sha.strip(), subject.strip(), body.strip()))
    return commits


def clean_semver_annotations(text: str) -> str:
    """Strip semver bump markers and collapse extra whitespace."""
    cleaned = SEMVER_TAG_RE.sub("", text)
    cleaned = re.sub(r"\s{2,}", " ", cleaned).strip()
    return cleaned


def escape_angle_brackets_outside_code(text: str) -> str:
    """Escape '<' and '>' outside inline backtick spans so generics render in GFM."""
    parts = INLINE_CODE_RE.split(text)
    escaped: list[str] = []
    for index, part in enumerate(parts):
        if index % 2 == 1:
            escaped.append(part)
        else:
            escaped.append(part.replace("<", "&lt;").replace(">", "&gt;"))
    return "".join(escaped)


def extract_effective_subject(subject: str, body: str) -> str:
    """Resolve PR merge commit titles to their meaningful first body line + (#PR)."""
    pr_match = PR_MERGE_RE.match(subject)
    if not pr_match:
        return clean_semver_annotations(subject)

    pr_number = pr_match.group(1)
    first_body_line = next((line.strip() for line in body.splitlines() if line.strip()), "")
    if not first_body_line:
        return clean_semver_annotations(subject)

    cleaned = clean_semver_annotations(first_body_line)
    pr_ref = f"(#{pr_number})"
    if pr_ref not in cleaned:
        cleaned = f"{cleaned} {pr_ref}"
    return cleaned


def format_commit_bullet(
    full_sha: str,
    short_sha: str,
    subject: str,
    body: str,
    repo: str,
) -> tuple[str, str]:
    """Classify a commit and return (section_key, formatted_markdown_bullet)."""
    effective_subject = extract_effective_subject(subject, body)
    has_breaking_body = bool(BREAKING_BODY_RE.search(body))

    conv_match = CONVENTIONAL_RE.match(effective_subject)
    if conv_match:
        commit_type = conv_match.group(1).lower()
        scope = conv_match.group(2).strip() if conv_match.group(2) else ""
        is_breaking = bool(conv_match.group(3)) or has_breaking_body
        description = conv_match.group(4).strip()

        if is_breaking:
            section = "breaking"
        else:
            section = TYPE_TO_SECTION.get(commit_type, "other")
            if section == "other":
                # Keep full type prefix when unknown so context isn't lost
                description = effective_subject
                scope = ""
    else:
        section = "breaking" if has_breaking_body else "other"
        scope = ""
        description = effective_subject

    description = escape_angle_brackets_outside_code(description)
    if repo:
        commit_ref = f"[`{short_sha}`](https://github.com/{repo}/commit/{full_sha})"
    else:
        commit_ref = f"`{short_sha}`"

    if scope:
        safe_scope = escape_angle_brackets_outside_code(scope)
        bullet = f"- **{safe_scope}**: {description} ({commit_ref})"
    else:
        bullet = f"- {description} ({commit_ref})"

    return section, bullet


def collect_packages(nupkgs_dir: str, version: str) -> list[str]:
    """Return sorted package IDs matching *.<version>.nupkg in nupkgs_dir."""
    if not nupkgs_dir:
        return []
    directory = Path(nupkgs_dir)
    if not directory.is_dir():
        return []

    suffix = f".{version}.nupkg"
    package_ids: list[str] = []
    for path in sorted(directory.glob(f"*{suffix}")):
        name = path.name
        if name.endswith(suffix):
            package_ids.append(name[: -len(suffix)])
    return package_ids


def generate_release_notes(
    new_version: str,
    previous_tag: str,
    to_ref: str,
    repo: str,
    nupkgs_dir: str,
) -> str:
    """Build full Markdown release notes string."""
    version = new_version.lstrip("v").strip()
    valid_prev_tag = resolve_valid_tag(previous_tag)
    rev_range = f"{valid_prev_tag}..{to_ref}" if valid_prev_tag else to_ref

    commits = fetch_commits(rev_range, include_merges=False)
    if not commits:
        commits = fetch_commits(rev_range, include_merges=True)

    buckets: dict[str, list[str]] = {key: [] for key, _ in SECTION_ORDER}
    for full_sha, short_sha, subject, body in commits:
        section, bullet = format_commit_bullet(full_sha, short_sha, subject, body, repo)
        buckets[section].append(bullet)

    lines: list[str] = ["## What's Changed", ""]

    has_changes = any(buckets[key] for key, _ in SECTION_ORDER)
    if has_changes:
        for key, heading in SECTION_ORDER:
            items = buckets[key]
            if not items:
                continue
            lines.append(heading)
            lines.extend(items)
            lines.append("")
    else:
        if valid_prev_tag:
            lines.append(f"_No code changes since `{valid_prev_tag}`._")
        else:
            lines.append("_Initial release._")
        lines.append("")

    packages = collect_packages(nupkgs_dir, version)
    if packages:
        lines.append("### 📦 Packages")
        for pkg_id in packages:
            lines.append(f"- `{pkg_id}` (`{version}`)")
        lines.append("")

    if valid_prev_tag and repo:
        lines.append(
            f"**Full Changelog**: https://github.com/{repo}/compare/{valid_prev_tag}...v{version}"
        )
        lines.append("")

    return "\n".join(lines).rstrip() + "\n"


def parse_args(argv: list[str]) -> argparse.Namespace:
    """Parse CLI arguments."""
    parser = argparse.ArgumentParser(
        description="Generate categorized Markdown release notes from git commits."
    )
    parser.add_argument(
        "--new-version",
        required=True,
        help="Target release version (e.g. 2.1.0 or v2.1.0).",
    )
    parser.add_argument(
        "--previous-tag",
        default="",
        help="Previous release tag (e.g. v2.0.0).",
    )
    parser.add_argument(
        "--to-ref",
        default="HEAD",
        help="Upper git ref for commit range (default: HEAD).",
    )
    parser.add_argument(
        "--repo",
        default="",
        help="GitHub repository slug in owner/repo format.",
    )
    parser.add_argument(
        "--nupkgs-dir",
        default="",
        help="Directory containing packed .nupkg files.",
    )
    parser.add_argument(
        "--output",
        default="",
        help="Optional output file path. Prints to stdout if omitted.",
    )
    return parser.parse_args(argv)


def main(argv: list[str]) -> int:
    """Entry point."""
    args = parse_args(argv)
    notes = generate_release_notes(
        new_version=args.new_version,
        previous_tag=args.previous_tag,
        to_ref=args.to_ref,
        repo=args.repo,
        nupkgs_dir=args.nupkgs_dir,
    )

    if args.output:
        output_path = Path(args.output)
        output_path.parent.mkdir(parents=True, exist_ok=True)
        output_path.write_text(notes, encoding="utf-8")
    else:
        sys.stdout.write(notes)

    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
