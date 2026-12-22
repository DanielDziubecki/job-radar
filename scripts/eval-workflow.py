#!/usr/bin/env python3
"""Trusted helper for the automatic eval workflow (.github/workflows/eval.yml, #122).

It runs from a checkout of main, never from the PR tree. Everything it reads from the PR is data, fetched through
the GitHub API (`gh api`) for the event's immutable head SHA, validated, and passed to main's eval runners only as
validated arguments or temporary prompt files.

Usage:
  eval-workflow.py classify --scratch <dir>
      Classifies the PR comparison for EVAL_BASE_SHA...EVAL_HEAD_SHA and writes `decision=<d>` to $GITHUB_OUTPUT:
        eligible  only eval inputs changed and every candidate validated (no comment, exit 0)
        skip      an eval input changed together with another path: posts the manual-eval pointer (exit 0)
        none      no eval input changed (no comment, exit 0)
        refused   incomplete comparison or invalid candidate: posts a content-free reason (exit 1)
  eval-workflow.py run --scratch <dir> --worker <JobRadar.Worker.dll> --extraction-dataset <dir>
                       --ranking-dataset <dir> --profile <file>
      Classifies again (same SHAs), runs `eval extraction` and `eval ranking` with the stage overrides, posts one
      metrics-only comment naming the head SHA, and exits 1 when either runner exits nonzero.
  eval-workflow.py manual-check --scratch <dir>
      The manual dispatch guard (.github/workflows/eval-dispatch.yml, #123): refuses (exit 1, a fixed `refused=` line,
      no comment) a malformed EVAL_PR_NUMBER or EVAL_HEAD_SHA, a missing, closed or fork PR, a head that is no longer
      EVAL_HEAD_SHA, a pinned prompt missing at that SHA or an invalid model pin. Never runs an eval.
  eval-workflow.py manual-run (same arguments as run)
      Guards again, runs both evals with the PR's pinned prompt files and model pins at EVAL_HEAD_SHA (main's paths,
      thresholds and pipeline values), checks the head once more and posts one metrics-only comment (none when the
      head moved); exits 1 when either runner exits nonzero.

Environment: GITHUB_REPOSITORY, EVAL_PR_NUMBER, EVAL_BASE_SHA, EVAL_HEAD_SHA, GH_TOKEN (for gh), Llm__ApiKey (run
only; passed to the runners and never to gh).
"""

import argparse
import base64
import json
import os
import re
import subprocess
import sys
from pathlib import Path

CONFIG_PATH = "src/JobRadar.Worker/Evals/eval-config.json"
MANUAL_WORKFLOW = ".github/workflows/eval-dispatch.yml"
MODEL_STAGES = ("extraction", "screening", "ranking", "embeddings")
PROMPT_STAGES = ("extraction", "screening", "ranking")
# GitHub's compare API lists at most 300 files; a list that long may be cut, so it is never trusted as complete.
MAX_COMPARE_FILES = 300
MAX_PROMPT_BYTES = 256 * 1024
MAX_METRICS_BYTES = 64 * 1024
SHA = re.compile(r"[0-9a-f]{40}", re.ASCII)
REPO = re.compile(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", re.ASCII)
PR_NUMBER = re.compile(r"[1-9][0-9]{0,9}", re.ASCII)
# The ModelSlug grammar of src/JobRadar.Worker/Evals/EvalConfig.cs (fullmatch, so a trailing newline never passes).
SLUG = re.compile(r"@?[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._-]*(:[a-z0-9][a-z0-9._-]*)?", re.ASCII)
SECRET_ENV = ("Llm__ApiKey",)
GITHUB_ENV = ("GH_TOKEN", "GITHUB_TOKEN")
RUNNER_STATUS = {0: "passed", 1: "below threshold", 2: "refused", 3: "operational failure"}
EXTRACTION_METRICS = (
    ("cases", "int"), ("salaryExactPercent", "num"), ("requiredSkillsF1", "num"), ("failures", "int"),
    ("costUsd", "num"), ("callsWithoutReportedCost", "int"), ("model", "slug"), ("passed", "bool"),
)
RANKING_METRICS = (
    ("mode", "mode"), ("cases", "int"), ("precisionAt5", "num"), ("thumbsUpInTop5", "int"),
    ("thumbsUpCutByHardFilter", "int"), ("thumbsUpCutByPrefilter", "int"), ("thumbsUpCutByScreening", "int"),
    ("scored", "int"), ("failed", "int"), ("costUsd", "num"), ("callsWithoutReportedCost", "int"),
    ("models.extraction", "slug"), ("models.screening", "slug"), ("models.ranking", "slug"),
    ("models.embeddings", "slug"), ("prefilterTopN", "int"), ("threshold", "num"), ("passed", "bool"),
)


class Refused(Exception):
    """A content-free refusal: the reason is a fixed code, never PR content (a detail is only a path from main)."""

    def __init__(self, code, detail=None):
        super().__init__(code)
        self.detail = detail


def is_slug(value, allow_preset):
    if not isinstance(value, str) or not 3 <= len(value) <= 100 or not value.isascii() or ".." in value:
        return False
    if not allow_preset and value.startswith("@"):
        return False
    return SLUG.fullmatch(value) is not None


def env(name, pattern):
    value = os.environ.get(name, "")
    if pattern.fullmatch(value) is None:
        raise Refused("bad_event")
    return value


def gh_env():
    return {k: v for k, v in os.environ.items() if k not in SECRET_ENV}


def gh_get(endpoint):
    result = subprocess.run(["gh", "api", endpoint], capture_output=True, env=gh_env(), check=False)
    if result.returncode != 0:
        raise Refused("api_unavailable")
    try:
        return json.loads(result.stdout)
    except ValueError as error:
        raise Refused("api_unavailable") from error


def post_comment(repo, pr, body, scratch):
    payload = scratch / "comment.json"
    payload.write_text(json.dumps({"body": body}), encoding="utf-8")
    result = subprocess.run(
        ["gh", "api", "-X", "POST", f"repos/{repo}/issues/{pr}/comments", "--input", str(payload)],
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=gh_env(), check=False)
    return result.returncode == 0


def strict_json(text):
    def no_duplicates(pairs):
        keys = [k for k, _ in pairs]
        if len(keys) != len(set(keys)):
            raise ValueError("duplicate key")
        return dict(pairs)

    def no_constants(_):
        raise ValueError("constant")

    return json.loads(text, object_pairs_hook=no_duplicates, parse_constant=no_constants)


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"))


def is_prompt_path(path):
    return "Prompts" in path.split("/")[:-1]


REGULAR_FILE_MODES = ("100644", "100755")
BLOB_SHA = re.compile(r"[0-9a-f]{40}", re.ASCII)


def head_tree(repo, head):
    """The head commit's full tree as {path: (mode, blob sha)}; a truncated tree is refused."""
    data = gh_get(f"repos/{repo}/git/trees/{head}?recursive=1")
    if not isinstance(data, dict) or data.get("truncated") is not False or not isinstance(data.get("tree"), list):
        raise Refused("candidate_unavailable")
    tree = {}
    for entry in data["tree"]:
        if isinstance(entry, dict) and isinstance(entry.get("path"), str):
            tree[entry["path"]] = (entry.get("mode"), entry.get("sha"))
    return tree


def is_regular(tree, path):
    mode, sha = tree.get(path, (None, None))
    return mode in REGULAR_FILE_MODES and isinstance(sha, str) and BLOB_SHA.fullmatch(sha) is not None


def fetch_file(repo, tree, path, refusal, detail=None):
    """The bytes of a regular file in the head tree; a symlink, submodule, directory or missing path is refused."""
    if not is_regular(tree, path):
        raise Refused(refusal, detail)
    data = gh_get(f"repos/{repo}/git/blobs/{tree[path][1]}")
    if not isinstance(data, dict) or data.get("encoding") != "base64" or not isinstance(data.get("content"), str):
        raise Refused("candidate_unavailable")
    try:
        return base64.b64decode(data["content"])
    except ValueError as error:
        raise Refused("candidate_unavailable") from error


def classify(scratch):
    """Returns (decision, plan); raises Refused for an incomplete comparison or an invalid candidate."""
    repo = env("GITHUB_REPOSITORY", REPO)
    base = env("EVAL_BASE_SHA", SHA)
    head = env("EVAL_HEAD_SHA", SHA)
    main_config = json.loads(Path(CONFIG_PATH).read_text(encoding="utf-8"))
    pinned_prompts = {main_config["prompts"][stage]: stage for stage in PROMPT_STAGES}

    comparison = gh_get(f"repos/{repo}/compare/{base}...{head}")
    files = comparison.get("files") if isinstance(comparison, dict) else None
    if not isinstance(files, list) or len(files) >= MAX_COMPARE_FILES:
        raise Refused("comparison_incomplete")

    eval_inputs, other = [], False
    for entry in files:
        if not isinstance(entry, dict) or not isinstance(entry.get("filename"), str):
            raise Refused("comparison_incomplete")
        names = [entry["filename"]]
        if isinstance(entry.get("previous_filename"), str):
            names.append(entry["previous_filename"])
        for name in names:
            if name == CONFIG_PATH or is_prompt_path(name):
                eval_inputs.append((name, entry.get("status"), name == entry["filename"]))
            else:
                other = True

    if not eval_inputs:
        return "none", None
    if other:
        return "skip", {"head": head}

    tree = head_tree(repo, head)
    plan = {"head": head, "prompts": {}, "models": {}}
    for name, status, is_current in eval_inputs:
        if name == CONFIG_PATH:
            if status in ("removed", "renamed") or not is_current:
                raise Refused("config_invalid")
            plan["models"] = candidate_models(fetch_file(repo, tree, CONFIG_PATH, "config_invalid"), main_config)
        elif name in pinned_prompts:
            if status in ("removed", "renamed") or not is_current:
                raise Refused("pinned_prompt_not_regular_file", name)
            stage = pinned_prompts[name]
            plan["prompts"][stage] = candidate_prompt(repo, tree, name, stage, scratch)
        elif is_current and status != "removed" and not is_regular(tree, name):
            # Only regular prompt files are eval inputs; a symlink or submodule under Prompts/ is refused.
            raise Refused("prompt_not_regular_file")
    return "eligible", plan


def candidate_prompt(repo, tree, path, stage, scratch):
    """Validates the prompt at main's pinned path in the head tree and writes it to scratch; returns that file."""
    content = fetch_file(repo, tree, path, "pinned_prompt_not_regular_file", path)
    if len(content) > MAX_PROMPT_BYTES:
        raise Refused("prompt_too_large", path)
    try:
        text = content.decode("utf-8")
    except UnicodeDecodeError as error:
        raise Refused("prompt_not_utf8", path) from error
    if not text.strip():
        raise Refused("prompt_empty", path)
    prompt_file = scratch / "prompts" / f"{stage}.md"
    prompt_file.parent.mkdir(parents=True, exist_ok=True)
    prompt_file.write_text(text, encoding="utf-8")
    return str(prompt_file)


def candidate_models(content, main_config):
    """The model pins that differ from main's; any non-model change or invalid slug is refused."""
    try:
        candidate = strict_json(content.decode("utf-8"))
    except (UnicodeDecodeError, ValueError) as error:
        raise Refused("config_invalid") from error
    if not isinstance(candidate, dict) or not isinstance(candidate.get("models"), dict):
        raise Refused("config_invalid")
    rest = {k: v for k, v in candidate.items() if k != "models"}
    main_rest = {k: v for k, v in main_config.items() if k != "models"}
    if canonical(rest) != canonical(main_rest):
        raise Refused("config_non_model_change")
    models = candidate["models"]
    if set(models) != set(main_config["models"]):
        raise Refused("config_non_model_change")
    overrides = {}
    for stage in MODEL_STAGES:
        if not is_slug(models[stage], allow_preset=False):
            raise Refused("config_invalid_model")
        if models[stage] != main_config["models"][stage]:
            overrides[stage] = models[stage]
    return overrides


def write_output(decision):
    path = os.environ.get("GITHUB_OUTPUT")
    if path:
        with open(path, "a", encoding="utf-8") as output:
            output.write(f"decision={decision}\n")


def cmd_classify(args):
    scratch = Path(args.scratch)
    scratch.mkdir(parents=True, exist_ok=True)
    try:
        repo = env("GITHUB_REPOSITORY", REPO)
        pr = env("EVAL_PR_NUMBER", PR_NUMBER)
        decision, plan = classify(scratch)
    except Refused as refusal:
        write_output("refused")
        print(f"refused={refusal}")
        head = os.environ.get("EVAL_HEAD_SHA", "")
        if str(refusal) != "bad_event":
            post_comment(repo, pr, refusal_comment(head, str(refusal)), scratch)
        return 1
    write_output(decision)
    print(f"decision={decision}")
    if decision == "skip":
        return 0 if post_comment(repo, pr, skip_comment(plan["head"]), scratch) else 1
    return 0


def refusal_comment(head, reason):
    return (f"### Automatic eval refused\n\nHead commit: `{head}`\n\nReason: `{reason}`. "
            "No eval ran and no eval credentials were used.")


def skip_comment(head):
    return (f"### Automatic eval skipped\n\nHead commit: `{head}`\n\nThis PR changes files outside the eval inputs "
            f"(prompt files under `**/Prompts/**` and the model pins in `{CONFIG_PATH}`), so no automatic eval runs. "
            f"Ask the owner to run the manual eval workflow (`{MANUAL_WORKFLOW}`, #123) after reviewing the diff.")


def runner_env():
    return {k: v for k, v in os.environ.items() if k not in GITHUB_ENV}


def run_runner(argv):
    result = subprocess.run(argv, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=runner_env(), check=False)
    return result.returncode


def read_metrics(path, allowlist):
    """Only the allowlisted aggregate values, each type-checked; None when the file is missing or unreadable."""
    try:
        if not path.is_file() or path.stat().st_size > MAX_METRICS_BYTES:
            return None
        data = strict_json(path.read_text(encoding="utf-8"))
    except (OSError, UnicodeDecodeError, ValueError):
        return None
    if not isinstance(data, dict):
        return None
    metrics = []
    for key, kind in allowlist:
        value = data
        for part in key.split("."):
            value = value.get(part) if isinstance(value, dict) else None
        if kind == "int" and isinstance(value, int) and not isinstance(value, bool):
            metrics.append((key, str(value)))
        elif kind == "num" and isinstance(value, (int, float)) and not isinstance(value, bool):
            metrics.append((key, f"{value:.4g}" if isinstance(value, float) else str(value)))
        elif kind == "bool" and isinstance(value, bool):
            metrics.append((key, "true" if value else "false"))
        elif kind == "slug" and is_slug(value, allow_preset=True):
            metrics.append((key, f"`{value}`"))
        elif kind == "mode" and value in ("gate", "baseline"):
            metrics.append((key, value))
    return metrics


def section(title, code, metrics):
    status = RUNNER_STATUS.get(code, f"failed (exit {code})")
    lines = [f"#### {title}: {status}", ""]
    if not metrics:
        lines.append("Metrics unavailable.")
    else:
        lines += ["| Metric | Value |", "| --- | --- |"] + [f"| {k} | {v} |" for k, v in metrics]
    return "\n".join(lines)


def cmd_run(args):
    scratch = Path(args.scratch)
    scratch.mkdir(parents=True, exist_ok=True)
    try:
        repo = env("GITHUB_REPOSITORY", REPO)
        pr = env("EVAL_PR_NUMBER", PR_NUMBER)
        decision, plan = classify(scratch)
    except Refused as refusal:
        print(f"refused={refusal}")
        return 1
    if decision != "eligible":
        print(f"refused=not_eligible ({decision})")
        return 1

    prompts, models = plan["prompts"], plan["models"]
    extraction_code, ranking_code, sections = run_evals(args, scratch, prompts, models)
    tested = [f"{stage} prompt" for stage in PROMPT_STAGES if stage in prompts]
    tested += [f"{stage} model `{models[stage]}`" for stage in MODEL_STAGES if stage in models]
    body = "\n\n".join([
        "### Eval results",
        f"Head commit: `{plan['head']}`",
        "Proposed changes evaluated: " + (", ".join(tested) if tested else "none (main's pins)") + ".",
        *sections,
    ])
    posted = post_comment(repo, pr, body, scratch)
    if not posted:
        print("comment=failed")
    return 0 if posted and extraction_code == 0 and ranking_code == 0 else 1


def run_evals(args, scratch, prompts, models):
    """Runs `eval extraction` then `eval ranking` with the overrides; returns both exit codes and the comment sections."""
    extraction_out, ranking_out = scratch / "extraction-metrics.json", scratch / "ranking-metrics.json"
    for out in (extraction_out, ranking_out):
        out.unlink(missing_ok=True)

    extraction = ["dotnet", args.worker, "eval", "extraction", "--dataset", args.extraction_dataset,
                  "--out", str(extraction_out)]
    if "extraction" in prompts:
        extraction += ["--prompt", prompts["extraction"]]
    if "extraction" in models:
        extraction += ["--model", models["extraction"]]

    ranking = ["dotnet", args.worker, "eval", "ranking", "--dataset", args.ranking_dataset,
               "--profile", args.profile, "--out", str(ranking_out)]
    for stage, flag in (("ranking", "--ranking-prompt"), ("screening", "--screening-prompt")):
        if stage in prompts:
            ranking += [flag, prompts[stage]]
    for stage, flag in (("ranking", "--ranking-model"), ("screening", "--screening-model"),
                        ("embeddings", "--embedding-model")):
        if stage in models:
            ranking += [flag, models[stage]]

    extraction_code = run_runner(extraction)
    ranking_code = run_runner(ranking)
    print(f"extraction_exit={extraction_code}")
    print(f"ranking_exit={ranking_code}")
    return extraction_code, ranking_code, [
        section("Extraction eval", extraction_code, read_metrics(extraction_out, EXTRACTION_METRICS)),
        section("Ranking eval", ranking_code, read_metrics(ranking_out, RANKING_METRICS)),
    ]


BAD_INPUT = "bad_input: pr_number must be a positive integer and sha a 40-character lowercase hex commit"
HEAD_MOVED = "head_moved: the PR head is no longer the reviewed commit; review the new head and dispatch again"


def refusal_line(refusal):
    return f"refused={refusal}" + (f" ({refusal.detail})" if refusal.detail else "")


def pull_request_at(repo, pr, sha):
    """Refuses unless the PR exists, is open, comes from this repository and its head is still the reviewed SHA."""
    try:
        pull = gh_get(f"repos/{repo}/pulls/{pr}")
    except Refused as error:
        raise Refused("pr_not_found") from error
    if not isinstance(pull, dict) or not isinstance(pull.get("head"), dict):
        raise Refused("pr_not_found")
    if pull.get("state") != "open":
        raise Refused("pr_not_open")
    head_repo = pull["head"].get("repo")
    if not isinstance(head_repo, dict) or head_repo.get("full_name") != repo:
        raise Refused("fork_pr")
    if pull["head"].get("sha") != sha:
        raise Refused(HEAD_MOVED)


def manual_models(content, main_config):
    """The PR's model pins that differ from main's; the rest of the PR's eval config is ignored (main's stays)."""
    try:
        candidate = strict_json(content.decode("utf-8"))
    except (UnicodeDecodeError, ValueError) as error:
        raise Refused("config_invalid") from error
    if not isinstance(candidate, dict) or not isinstance(candidate.get("models"), dict):
        raise Refused("config_invalid")
    models = candidate["models"]
    if set(models) != set(main_config["models"]):
        raise Refused("config_invalid")
    overrides = {}
    for stage in MODEL_STAGES:
        if not is_slug(models[stage], allow_preset=False):
            raise Refused("config_invalid_model")
        if models[stage] != main_config["models"][stage]:
            overrides[stage] = models[stage]
    return overrides


def manual_inputs():
    repo = env("GITHUB_REPOSITORY", REPO)
    pr, sha = os.environ.get("EVAL_PR_NUMBER", ""), os.environ.get("EVAL_HEAD_SHA", "")
    if PR_NUMBER.fullmatch(pr) is None or SHA.fullmatch(sha) is None:
        raise Refused(BAD_INPUT)
    return repo, pr, sha


def manual_plan(scratch):
    """Guards a manual dispatch and reads the PR's pinned prompts and model pins at the reviewed SHA, as data."""
    repo, pr, sha = manual_inputs()
    pull_request_at(repo, pr, sha)
    main_config = json.loads(Path(CONFIG_PATH).read_text(encoding="utf-8"))
    tree = head_tree(repo, sha)
    plan = {"repo": repo, "pr": pr, "head": sha, "prompts": {}}
    for stage in PROMPT_STAGES:
        plan["prompts"][stage] = candidate_prompt(repo, tree, main_config["prompts"][stage], stage, scratch)
    plan["models"] = manual_models(fetch_file(repo, tree, CONFIG_PATH, "config_invalid"), main_config)
    return plan


def cmd_manual_check(args):
    scratch = Path(args.scratch)
    scratch.mkdir(parents=True, exist_ok=True)
    try:
        manual_plan(scratch)
    except Refused as refusal:
        print(refusal_line(refusal))
        return 1
    print("manual=eligible")
    return 0


def cmd_manual_run(args):
    scratch = Path(args.scratch)
    scratch.mkdir(parents=True, exist_ok=True)
    try:
        plan = manual_plan(scratch)
    except Refused as refusal:
        print(refusal_line(refusal))
        return 1
    extraction_code, ranking_code, sections = run_evals(args, scratch, plan["prompts"], plan["models"])
    try:
        pull_request_at(plan["repo"], plan["pr"], plan["head"])
    except Refused as refusal:
        print(refusal_line(refusal))
        return 1
    tested = [f"{stage} model `{plan['models'][stage]}`" for stage in MODEL_STAGES if stage in plan["models"]]
    body = "\n\n".join([
        "### Manual eval results",
        f"Head commit: `{plan['head']}`",
        "Main's eval runners with this commit's prompt files"
        + (" and " + ", ".join(tested) if tested else " and main's model pins") + ".",
        *sections,
    ])
    posted = post_comment(plan["repo"], plan["pr"], body, scratch)
    if not posted:
        print("comment=failed")
    return 0 if posted and extraction_code == 0 and ranking_code == 0 else 1


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    classify_parser = commands.add_parser("classify")
    classify_parser.add_argument("--scratch", required=True)
    manual_check_parser = commands.add_parser("manual-check")
    manual_check_parser.add_argument("--scratch", required=True)
    for command in ("run", "manual-run"):
        run_parser = commands.add_parser(command)
        for name in ("--scratch", "--worker", "--extraction-dataset", "--ranking-dataset", "--profile"):
            run_parser.add_argument(name, required=True)
    args = parser.parse_args(argv)
    handlers = {"classify": cmd_classify, "run": cmd_run, "manual-check": cmd_manual_check, "manual-run": cmd_manual_run}
    return handlers[args.command](args)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
