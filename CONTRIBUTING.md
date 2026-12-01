# Contributing to ModAgent

Thank you for contributing to `ModAgent`!

## Architectural Constraints

1. **Target `netstandard2.0`**: Keep `src/ModAgent` strictly compatible with `.NET Framework 4.7.2` and Unity Mono.
2. **No Extra Dependencies**: Only `Newtonsoft.Json` and built-in `System.Net.Http` are allowed in `ModAgent`. Do not introduce `System.Text.Json`, `System.Memory`, `System.Buffers`, `Microsoft.Bcl.AsyncInterfaces`, or polyfill packages.
3. **Engine Independence**: Never reference `UnityEngine`, `Verse`, `TaleWorlds`, or any game-specific assemblies in `ModAgent`.

## Branching & Commit Guidelines

- `main`: stable release branch.
- `develop`: integration branch for upcoming changes.
- Feature branches: `feat/<topic>`, `fix/<topic>`, `docs/<topic>`, `test/<topic>`, `chore/<topic>`.
- Follow [Conventional Commits](https://www.conventionalcommits.org/) (e.g., `feat(tools): ...`, `fix(compaction): ...`, `docs: ...`).

## Pull Request Checklist

- [ ] Code builds cleanly in Release mode with zero warnings (`dotnet build -c Release`).
- [ ] All unit tests pass (`dotnet test -c Release`).
- [ ] New public APIs include concise XML doc comments where helpful.
- [ ] `CHANGELOG.md` is updated for user-facing changes.
