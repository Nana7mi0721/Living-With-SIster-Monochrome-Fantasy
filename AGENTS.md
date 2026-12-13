# AGENTS.md

Run checks before finishing (aligned with `.github/workflows/ci.yml`):
- `python3 tools/lint_repo_hygiene.py`
- `python3 tools/lint_decisions.py`
- `python3 tools/release_audit.py --repo-scan`
- `python3 -m compileall -q tools converter`
- `for f in tools/*.sh; do bash -n "$f"; done`
- `python3 -m unittest discover -s converter/tests -p "test_*.py"`
- `python3 -m unittest discover -s tools -p "test_*.py"`
- `python3 -m unittest discover -s tools/mobile -p "test_*.py"`
- `dotnet build godot/Lwsmf.csproj -c Release -warnaserror` & `dotnet test godot/core_cs.Tests/CoreCs.Tests.csproj -c Release --nologo`
- `bash tools/godot_check.sh` (single Godot scene: `python3 tools/run_godot_test.py <scene> --timeout 60`; never invoke raw `godot --headless`).

Git workflow:
- Commit autonomously once a discrete part or milestone of changes is complete and verified (staging only relevant tracked/target files, never untracked private docs or commercial assets).
- Push to the remote branch after a round of tasks is finished and checks pass.
