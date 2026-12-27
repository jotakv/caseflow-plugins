# CaseFlow Plugins

Server-side business rules for CaseFlow (EPIC 04): a pure domain library tested offline, and the single
classic Dataverse plug-in assembly that hosts it (task `CF-D1-002`).

**Status:** `CF-FIX-04` Phase A (offline unification and security hardening). The three operations deployed in
DEV (`AssignCaseWork`, `TransitionRequestStatus`, `SubmitWorkReport`) live here now, with the F-01..F-12 fixes.
The fixed versions and `ValidateRequest` have **not** been registered or run against Dataverse.

```powershell
dotnet build CaseFlow.Plugins.slnx -c Release
dotnet test tests/CaseFlow.Plugins.Tests/CaseFlow.Plugins.Tests.csproj -c Release
dotnet test tests/CaseFlow.Plugins.AdapterTests/CaseFlow.Plugins.AdapterTests.csproj -c Release   # Windows (.NET Framework)
python scripts/register_plugins.py --dry-run
```

## Architecture

| Project | Target | Role |
|---|---|---|
| `src/CaseFlow.Plugins.Domain` | `net462;net10.0` | Pure rules, no Dataverse SDK. `net10.0` is what the tests run; `net462` proves the same sources build for the sandbox. |
| `src/CaseFlow.Plugins` | `net462` | The one DLL uploaded to Dataverse (sandbox, classic assembly, no dependent assemblies). It compiles the Domain sources in directly (`Compile Include="..\CaseFlow.Plugins.Domain\**\*.cs"`), so no second DLL or ILMerge is involved. |
| `tests/CaseFlow.Plugins.Tests` | `net10.0` | xUnit tests of the Domain, offline. |
| `tests/CaseFlow.Plugins.AdapterTests` | `net462` | xUnit tests of the real plug-in classes against an in-memory Dataverse that records which identity (caller or elevated) makes each call. |

`Net462Compat.cs` supplies, for .NET Framework only, the compiler types the Domain needs (`IsExternalInit`,
`RequiredMemberAttribute`, `CompilerFeatureRequiredAttribute`, `SetsRequiredMembersAttribute`,
`CallerArgumentExpressionAttribute`), a minimal `System.DateOnly`, and C# 14 static extension members for
`ArgumentNullException.ThrowIfNull`, `Enum.IsDefined<T>` and `string.Create(IFormatProvider, …)`.

### Domain (`src/CaseFlow.Plugins.Domain`)

| File | Story | Purpose |
|---|---|---|
| `CaseFlowConstants.cs` | — | `al_*` names, `12091*` choices, the six security roles, trusted Custom APIs |
| `RequestTransitionEngine.cs` | US-04.1 | 15-row transition matrix, authorization, idempotency, concurrency, dates |
| `StatusHistoryFactory.cs` | US-04.6 | Immutable `al_statushistory` entry |
| `RequestValidationRules.cs` | US-04.2 | `al_request` Create and Update rules |
| `AssignCaseWorkContract.cs` | US-04.3 | `al_AssignCaseWork` DTOs, payload validation and `AssignmentPolicy` (caller roles, state guards) |
| `WorkItemStartPolicy.cs` | US-04.1 | Which work items `StartWork` / `ResumeWork` may move |
| `SubmitWorkReportRules.cs` | US-04.4 | Work report replay, state, minimum fields, versioning and request completion |
| `DomainErrors.cs` | — | `CF_ERR_*` codes, domain exception, validation result, `ErrorCategoryMapper` |

Row 15 (`Close`) starts from either `Approved` or `Rejected`, so the 15 rows cover 16 status pairs.

### Plug-in assembly (`src/CaseFlow.Plugins`)

| Type | Registration | Story |
|---|---|---|
| `PluginBase` | — | Error mapping and sanitizing for every plug-in |
| `Common` | — | Parameters, authorization, request lock and status history shared by the Custom APIs |
| `AssignCaseWork` | Main operation of Custom API `al_AssignCaseWork` | US-04.3 |
| `TransitionRequestStatus` | Main operation of Custom API `al_TransitionRequestStatus` (unbound) | US-04.1 + US-04.6 |
| `SubmitWorkReport` | Main operation of Custom API `al_SubmitWorkReport` (unbound) | US-04.4 |
| `ValidateRequest` | `al_request` Create and Update, PreOperation (20), synchronous, Update pre-image `PreImage` | US-04.2 |

### Order and identity of every Custom API

1. Parse the input and check the contract.
2. Authorize `InitiatingUserId`: security roles or the active `al_assignment` (user or team member). Operations
   authorized by role alone also require the caller's own Write access to that `al_request`, because the
   elevated service ignores business units.
3. Lock the `al_request` row (rewrites `al_laststatuschangedon`, never `al_requeststatus`).
4. Read the current state again and look for a replay.
5. Check the business rules.
6. Write, always recording `InitiatingUserId` as `al_actoruserid`.

Every read and write uses the elevated service (`CreateOrganizationService(null)`). **Never** grant Write on
`al_request` or Create on `al_statushistory` to `CaseFlow - Technician` or `CaseFlow - Reviewer`.

### Error messages

Every refusal is an `InvalidPluginExecutionException(OperationStatus.Failed, …)` whose message starts with a
category prefix, classified by the EPIC 05 flows. Refusals from the Domain add their code after the prefix:
`CASEFLOW_CONFLICT: CF_ERR_CONCURRENCY_CONFLICT: …`.

| `CF_ERR_*` | Prefix |
|---|---|
| `INVALID_INPUT`, `PORTAL_AUTH_NOT_CONFIGURED` | `CASEFLOW_CONTRACT` |
| `CONCURRENCY_CONFLICT`, `IDEMPOTENCY_CONFLICT`, a duplicate alternate key | `CASEFLOW_CONFLICT` |
| `UNAUTHORIZED` | `CASEFLOW_AUTHORIZATION` |
| `INVALID_TRANSITION`, `PRECONDITION_FAILED`, anything else | `CASEFLOW_FUNCTIONAL` |

Platform faults and unexpected exceptions become `CASEFLOW_INFRASTRUCTURE: Operation failed (correlation=…).`
The detail (privilege names, ids) goes only to the plug-in trace.

## `al_TransitionRequestStatus`

Inputs: `RequestId`, `TargetStatus`, `Action`, `Reason`, `ActorChannel`, `OperationKey`, `CorrelationId`,
`ExpectedRowVersion` (optional), `WorkItemId` (optional). Outputs: `Success`, `PreviousStatus`,
`CurrentStatus`, `WasDuplicate`, `StatusHistoryId`, `CurrentRowVersion`.

| Direct action | Who | Preconditions |
|---|---|---|
| `Submit` | System Administrator, Officer, Administrator | Required fields, active and valid request type |
| `StartReview`, `MoveToFinalDecision` | Assigned officer (user or team member) | `MoveToFinalDecision`: every work item Accepted when the type requires technical work |
| `StartWork`, `ResumeWork` | Technician assigned to the work item | A work item in the matching state |
| `Close` | System Administrator, Officer, Approver, Administrator, Portal & Integration | Current published resolution and its `RESOLVED\|…` communication |

- Any other action of the matrix is refused with the name of the Custom API that owns it.
- `OperationKey` makes a retry return the recorded result (`WasDuplicate = true`); the same key for anything
  else is a conflict.
- `StartWork` / `ResumeWork` on a request already In Progress move only the work item: no `al_statushistory`,
  and `StatusHistoryId` is the empty GUID.
- The Power Pages channel is refused for every action until portal identity is resolved (`KB-Q07`).
- The adapter takes the matrix from `RequestTransitionEngine.Rules` but not the authorization of
  `RequestTransitionEngine.Execute`, which has no System Administrator or Administrator.

## `al_SubmitWorkReport`

Inputs: `WorkReportId`, `ClientOperationId` (optional), `CorrelationId` (optional). Outputs: `Success`,
`WorkReportId`, `VersionNumber`, `WasDuplicate`. Only the technician assigned to the work item can submit. The
previous report becomes Superseded with its content unchanged, whoever wrote it. The request moves to Work
Completed only when every work item that is not Cancelled is Submitted or Accepted.

## `ValidateRequest`

A write is trusted only when the server-side `ParentContext` chain contains `al_TransitionRequestStatus`,
`al_AssignCaseWork`, `al_SubmitWorkReport`, `al_PublishResolution` or `al_RequestAdditionalInfo`. `Depth`
and caller input are never used. Any other Update of a server-owned column is refused.

On Create by a holder of `CaseFlow - Portal & Integration` or `Portal Application User`, `al_sourcechannel` is always set to Power Pages
(`120910000`), whatever the payload says. Other callers keep the value they send.

## Signing and DEV

The assembly registered in DEV is strong-name signed with `PublicKeyToken=7721c60528b681d1`. Dataverse only
accepts an update of that assembly signed with the same key.

- `CaseFlow.Plugins.snk` is **not** in the repository (`*.snk` is ignored). Offline builds are unsigned.
- Before any DEV upload, place the original key at `src/CaseFlow.Plugins/CaseFlow.Plugins.snk`, rebuild,
  and run `python scripts/register_plugins.py --check-token src/CaseFlow.Plugins/bin/Release/net462/CaseFlow.Plugins.dll`.
  It exits 1 for an unsigned DLL or any other token. A new key would produce a different token and break the
  update of the existing assembly.
- Upload only `CaseFlow.Plugins.dll`. The other DLLs in `bin` are SDK copies the sandbox already provides.

`scripts/register_plugins.py` (Python 3.10+, standard library only):

| Option | Effect |
|---|---|
| `--check-token DLL` | Reads the public key token from the assembly metadata in pure Python; fail-closed. |
| `--dry-run` | Prints the idempotent plan: update the assembly in place, create the missing plug-in types, Custom APIs and parameters, set `ExecutePrivilegeName` on `al_AssignCaseWork` (skipped until `--execute-privilege-name` is given), and last the `ValidateRequest` steps. No remote calls. |
| `--apply` | Phase B, DEV only: applies that plan. **Not yet run.** |

Before its first write, `--apply` requires a passing token check, `--confirm-env DEV`, `CASEFLOW_DATAVERSE_URL`,
an Azure CLI session (`az login`), and an organization that answers with the id in `CASEFLOW_DEV_ORGANIZATION_ID`
and the friendly name `DEV`. It never creates a second assembly or deletes anything. Registered rows that differ
from the plan are printed as `DRIFT` and left unchanged; the command then exits 1, and drift in a Custom API
also stops the `ValidateRequest` steps from being registered.

## `al_AssignCaseWork` contract: DEV vs Gate 0

The DEV contract prevails (CF-D1-002). The DTOs and the code follow DEV: 9 inputs, `AssignmentKey` and
`ActorChannel` optional, outputs `AssignmentId`, `Outcome` (`Created`/`Reused`), `Sequence`, `SupersededCount`. US-04.3 and
Gate 0 still describe `AssignmentKey` as required and return `Success`, `WasDuplicate`, `ResultCode`. That
drift is documented, not resolved here.

## Known gaps

- **Not run against Dataverse.** The adapter tests use a fake: they prove the identity, order and result of each
  call, not real privileges, locking or nested pipelines.
- **`al_resolution.al_ispublished`** is not in `caseflow.yaml` and is documented as pending deployment in DEV.
  Until it exists, `Close` fails with `CASEFLOW_INFRASTRUCTURE`.
- **`al_sourcechannel` stamping** applies to every holder of `CaseFlow - Portal & Integration` or `Portal Application User`, including flow and
  integration identities, and the column is not protected on Update.
- **`ExpectedRowVersion` / `CurrentRowVersion` / `WorkItemId`** are additive proposals still awaiting approval
  (`KB-US-04.1-R01`).
- **`ExecutePrivilegeName`** for `al_AssignCaseWork` (`G-15`) has no agreed value.
- **US-04.2 is partly covered.** Not implemented: `ownerid`, parent and request-number immutability,
  post-resolution edit locks, `al_laststatuschangedon` on Create, Delete/Assign/SetState, and tables
  other than `al_request`. The pre-image is read but not yet used by any rule.
- **`Administrator`** and System Administrator can `Submit`, `Close` and assign, as in DEV, although the matrix of
  `RequestTransitionEngine` lists no transitions for them. Which one is right is still an open decision.
