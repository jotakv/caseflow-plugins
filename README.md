# CaseFlow Plugins

Server-side business rules for CaseFlow (EPIC 04) as a pure .NET library, tested offline.

**Status:** domain rules only. There are no `IPlugin` classes here, and nothing in this repository
has been deployed or tested against Dataverse.

```powershell
dotnet build -c Release
dotnet test -c Release
```

## Contents

| File in `src/CaseFlow.Plugins.Domain` | Story | Purpose |
|---|---|---|
| `CaseFlowConstants.cs` | — | `al_*` names, `12091*` choices, the six security roles |
| `RequestTransitionEngine.cs` | US-04.1 | 15-row transition matrix, authorization, idempotency, concurrency, dates |
| `StatusHistoryFactory.cs` | US-04.6 | Immutable `al_statushistory` entry |
| `RequestValidationRules.cs` | US-04.2 | `al_request` Create and Update rules |
| `AssignCaseWorkContract.cs` | US-04.3 | `al_AssignCaseWork` DTOs and payload validation |
| `DomainErrors.cs` | — | `CF_ERR_*` codes, domain exception, validation result |

Row 15 (`Close`) starts from either `Approved` or `Rejected`, so the 15 rows cover 16 status pairs.

## What the Dataverse adapter must do

The library decides; it cannot read or write Dataverse. The adapter must:

1. Take the actor's identity, roles, record access and assignment from the server context, never from
   parameters. `VerifiedContactId` stays null until portal identity is resolved (`KB-Q07`), which keeps
   the Power Pages route blocked.
2. Verify each `TransitionPreconditions` flag inside the transaction. Unreported flags are refusals.
3. Look up `OperationKey` across all requests and pass any match in `RecordedOperations`.
4. Update `al_request` with `IfRowVersionMatches` and `RequiredRowVersion`, then insert the history row,
   in one transaction. Write neither when `IdempotentReplay` is true.
5. Map `CaseFlowDomainException` to `InvalidPluginExecutionException` and let it propagate, so
   Dataverse rolls back.
6. Derive `isTrustedCustomApiContext` from a server-side `SharedVariables` marker, never from `Depth`.

## Known gaps

- **Target framework.** Dataverse sandbox plug-ins run on .NET Framework 4.6.2, so this `net10.0`
  assembly cannot be registered as is. The rules must be retargeted or multi-targeted first.
- **`al_AssignCaseWork` contract drift.** The DTOs follow the version deployed in DEV (`AssignmentKey`
  optional; `Outcome`, `Sequence`, `SupersededCount`). US-04.3 and Gate 0 still describe `AssignmentKey`
  as required and return `Success`, `WasDuplicate`, `ResultCode`.
- **`ExpectedRowVersion`** is optional. The spec proposes it as mandatory for interactive clients, but
  that is not yet approved.
- **US-04.2 is partly covered.** Not implemented: `ownerid`, parent and request-number immutability,
  post-resolution edit locks, `al_laststatuschangedon` on Create, Delete/Assign/SetState, and tables
  other than `al_request`.
- **`Administrator`** is granted no transitions, because the matrix lists none for that role.
