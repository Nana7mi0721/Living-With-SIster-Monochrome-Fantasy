# AGENTS.md

Run checks before finishing:
- `python3 tools/lint_repo_hygiene.py`
- `python3 tools/release_audit.py --repo-scan`
- `python3 -m unittest discover -s converter/tests -p "test_*.py"`
- `bash tools/godot_check.sh` (single Godot scene: `python3 tools/run_godot_test.py <scene> --timeout 60`; never invoke raw `godot --headless`).
