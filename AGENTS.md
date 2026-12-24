# Agent instructions — CaseFlow Plugins

Follow `../allsetic/AGENTS.md` for shared Factory rules, authorization boundaries and
handoffs. Read `README.md` for scope, adapter obligations and known gaps.

- Specs live in `../CaseFlow/docs/sdd/epic-04/specs/` and are read-only from here. If code and
  spec disagree, record the conflict; do not silently pick one.
- Keep `CaseFlow.Plugins.Domain` pure: no Dataverse SDK, I/O, clock reads or mutable shared state.
- The transition matrix is transcribed independently in the tests. Change both only with a spec change.
- Use real `al_*` names and `12091*` values. Never invent or renumber them.
- Error messages must not contain record data, identities or secrets (`LAW-05`).
- Run `dotnet build -c Release` and `dotnet test -c Release` from this repository root.
- Do not register or deploy assemblies, stage, commit or push without explicit session authorization.
