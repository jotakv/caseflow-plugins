# CaseFlow Plugins

Server-side business rules for CaseFlow (EPIC 04): a pure domain library tested offline, and the single
classic Dataverse plug-in assembly that hosts it (task `CF-D1-002`).

**Status:**
- `CF-FIX-04` Phase A+B completed (`al_AssignCaseWork`, `al_TransitionRequestStatus`, `al_SubmitWorkReport`, and
  `ValidateRequest` deployed and verified `28/28` PASS non-admin in DEV on `2026-12-27`).
- Read-only DEV verification (`2026-12-29`) confirmed `1` `CaseFlow.Plugins` assembly (`1.0.0.0`,
  `PublicKeyToken=7721c60528b681d1`), `11/11` plug-in types, `5/5` Custom APIs (`0 DRIFT`, `al_ReviewWorkReport`
  Gate 1 approved `2026-12-29`; `ExecutePrivilegeName` open per `G-15`), and all `18/18` `US-04.2` Phase 1+2
  validation steps (`ACTIVE OK`, `0 DRIFT`). Remaining: multi-role Rung 4 functional regression for
  `al_ReviewWorkReport`/`al_PublishResolution` and live in-app MDA button verification.

```powershell
dotnet build CaseFlow.Plugins.slnx -c Release
dotnet test tests/CaseFlow.Plugins.Tests/CaseFlow.Plugins.Tests.csproj -c Release
dotnet test tests/CaseFlow.Plugins.AdapterTests/CaseFlow.Plugins.AdapterTests.csproj -c Release   # Windows (.NET Framework)
python scripts/register_plugins.py --dry-run
```

On Linux the adapter tests run under Mono with the xUnit console runner (`xunit.runner.console` 2.9.3, `net462`):

```bash
mono xunit.console.exe tests/CaseFlow.Plugins.AdapterTests/bin/Release/net462/CaseFlow.Plugins.AdapterTests.dll -noshadow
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
| `ResolutionRules.cs` | US-04.4, US-04.5 | Pure rules for `al_ReviewWorkReport` and `al_PublishResolution` |
| `TableValidationRules.cs` | US-04.2 | Child-table invariants (`al_workitem`, `al_workreport`, `al_assignment`, `al_review`, `al_resolution`) |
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
| `ReviewWorkReport` | Main operation of Custom API `al_ReviewWorkReport` (unbound) | US-04.4 |
| `PublishResolution` | Main operation of Custom API `al_PublishResolution` (unbound) | US-04.5 |
| `ValidateRequest` | `al_request` Create, Update, Delete | US-04.2 |
| `ValidateWorkItem` | `al_workitem` Create, Update, Delete | US-04.2 |
| `ValidateWorkReport` | `al_workreport` Create, Update, Delete | US-04.2 |
| `ValidateAssignment` | `al_assignment` Create, Update, Delete | US-04.2 |
| `ValidateReview` | `al_review` Create, Update, Delete (phase 2) | US-04.2 |
| `ValidateResolution` | `al_resolution` Create, Update, Delete (phase 2) | US-04.2 |

Every validation step is PreOperation (20), synchronous, without filtering attributes; Update and Delete carry
the pre-image `PreImage`. `TableValidationPlugin` is their common base.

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

## `al_ReviewWorkReport`

Contract of US-04.4 section 3.3 (**Gate 1 approved `2026-12-29`**). Inputs: `WorkReportId`, `ReviewDecision`
(`120910000` Accepted, `120910001` Returned for Correction), `Comments` (required), `ReturnReason` (required when
returned), `OperationKey` (required), `CorrelationId` (optional). Outputs: `Success`, `ReviewId`,
`WorkItemStatus`, `RequestStatus`, `WasDuplicate`.

- Caller: `CaseFlow - Reviewer`, `CaseFlow - Officer` or System Administrator, with read access to the request,
  and never the report author (RN-21).
- The report must be Submitted, its work item Submitted, and the request In Progress, Work Completed or Returned
  to Technician.
- Creates one immutable `al_review` (reviewer and date set by the server).
- Accepted: report and work item Accepted (`al_completedon`); the request moves Work Completed → Pending Final
  Decision (`AcceptWork`) only when every other non-cancelled work item is Accepted.
- Returned: the report stays Submitted with its content, the work item becomes Returned, and a Work Completed
  request moves to Returned to Technician (`ReturnToTechnician`, with the return reason in the history).
- A report is reviewed once: the same decision by the same reviewer is a replay (`WasDuplicate`); any other
  second review fails with `CF_ERR_IDEMPOTENCY_CONFLICT`.

## `al_PublishResolution`

Contract G0-04 of US-04.5. Inputs: `RequestId`, `Decision` (`120910000` Approved, `120910001` Rejected), `Reason`
and `PublicMessage` (required, ≤ 4000), `InternalNotes` (optional), `EffectiveFrom`/`EffectiveTo` (optional dates,
from ≤ to), `OperationKey` (required, ≤ 200), `CorrelationId` (optional). Outputs: `Success`, `ResolutionId`,
`VersionNumber`, `WasDuplicate`.

- Caller: `CaseFlow - Approver` or System Administrator with read access to the request, and not the author of an
  accepted work report of the same request (DP-05 default).
- Preconditions: Pending Final Decision; every non-cancelled work item Accepted when the request type requires
  technical work; no Open `al_informationrequest`; no current published resolution (rectification is not
  enabled).
- Writes: `al_resolution` (next version, current, published; decider and dates set by the server), the request
  Approved or Rejected with `al_resolvedon`, and `al_statushistory` `Approve`/`Reject` with the key.
- Idempotent by `OperationKey` in `al_statushistory`; the same key for another request or decision is a conflict.
- Sends no e-mail: US-05.4 reacts to the published current resolution. `Close` stays in
  `al_TransitionRequestStatus`. `InternalNotes` never reaches the trace.

## `ValidateRequest`

A write is trusted only when the server-side `ParentContext` chain contains `al_TransitionRequestStatus`,
`al_AssignCaseWork`, `al_SubmitWorkReport`, `al_PublishResolution` or `al_RequestAdditionalInfo`. `Depth`
and caller input are never used. Any other Update of a server-owned column is refused.

On Create by a holder of `CaseFlow - Portal & Integration` or `Portal Application User`, `al_sourcechannel` is always set to Power Pages
(`120910000`), whatever the payload says. Other callers keep the value they send.

Outside a trusted Custom API:

- Update refuses `al_requeststatus`, `al_submittedon`, `al_resolvedon`, `al_closedon`, `al_laststatuschangedon`,
  `al_requestnumber`, `ownerid`, `statecode` and `statuscode` (`CASEFLOW_AUTHORIZATION`). Assign and SetState
  reach the pipeline as Update of `ownerid` and `statecode`, so they are covered too.
- Once the pre-image is past `Draft`, `al_applicantcontactid`, `al_applicantaccountid`, `al_requesttypeid`,
  `al_sourcechannel` and `al_receivedon` are frozen (`CASEFLOW_FUNCTIONAL`, RN-02, RN-20).
- In `Approved`, `Rejected` or `Closed` every business column is frozen (RN-15).
- Portal identities cannot change `al_sourcechannel` on Update, not even on a draft.
- Delete is refused unless the request is a draft (RN-23).

## Validation of the child tables (US-04.2)

Each table trusts only the Custom APIs that own it (`CustomApiNames.TrustedFor*Writes`):

| Table | Trusted Custom APIs | Outside them |
|---|---|---|
| `al_workitem` | AssignCaseWork, TransitionRequestStatus, SubmitWorkReport, ReviewWorkReport | Create only as `Pending`, with its request, no server dates, not on a resolved request. Update cannot touch status, request, owner, state or dates; frozen once the request is resolved. Delete only while `Pending` on an open request. |
| `al_workreport` | SubmitWorkReport, ReviewWorkReport | Create only as `Draft` by its own author, version ≥ 1, no `al_submittedon`, superseding only an earlier version of the same work item, not on accepted or cancelled work or a resolved request. Status, owner, state, work item, version, author, superseded report and client operation id are never edited; a non-draft report is immutable (RN-12). Delete only of drafts. |
| `al_assignment` | AssignCaseWork | No direct Create, no direct change of any column but `al_name`, no Delete. Even inside the API: exactly one assignee (user XOR team) and a work item for technicians. |
| `al_review` | ReviewWorkReport | No direct Create; immutable; no Delete. Inside the API: report and decision required, return reason required when returned (RN-13). |
| `al_resolution` | PublishResolution | No direct Create or Update; no Delete. Inside the API: request required, `al_effectivefrom` ≤ `al_effectiveto`. |

Platform System Administrator keeps Delete on every table for DEV test-data hygiene only (pre-PROD review
against RN-23 required); the Restrict relationships still prevent deleting a parent with children. Every lookup reads with the elevated
service, and a missing pre-image falls back to an elevated read.

**Phase 2.** Register `al_ReviewWorkReport` and `al_PublishResolution` first. Registering the
`al_review` and `al_resolution` steps before them would leave no way to record a review or a resolution, so
`register_plugins.py` plans them only with `--with-review-resolution`.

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
| `--dry-run` | Prints the idempotent plan: update the assembly in place, create the missing plug-in types, Custom APIs and parameters, set `ExecutePrivilegeName` on `al_AssignCaseWork` (skipped until `--execute-privilege-name` is given), and last the validation steps (phase 1; phase 2 with `--with-review-resolution`). No remote calls. |
| `--apply` | Phase B, DEV only: applies that plan. Phase B and Phase 2 (`--with-review-resolution`) are reported applied in DEV; any re-run remains DEV-only and requires explicit session authorization. |

Before its first write, `--apply` requires a passing token check, `--confirm-env DEV`, `CASEFLOW_DATAVERSE_URL`,
an Azure CLI session (`az login`), and an organization that answers with the id in `CASEFLOW_DEV_ORGANIZATION_ID`
and the friendly name `DEV`. It never creates a second assembly or deletes anything. Registered rows that differ
from the plan are printed as `DRIFT` and left unchanged; the command then exits 1, and drift in a Custom API
also stops the validation steps from being registered. Exception: the filtering attributes of a validation step
and the attributes of its pre-image belong to the plan and are updated in place (the DEV `al_request` Update step
still filters on five columns).

## `al_AssignCaseWork` contract: DEV vs Gate 0

The DEV contract prevails (CF-D1-002). The DTOs and the code follow DEV: 9 inputs, `AssignmentKey` and
`ActorChannel` optional, outputs `AssignmentId`, `Outcome` (`Created`/`Reused`), `Sequence`, `SupersededCount`. US-04.3 and
Gate 0 still describe `AssignmentKey` as required and return `Success`, `WasDuplicate`, `ResultCode`. That
drift is documented, not resolved here.

## Known gaps

- **Not run against Dataverse.** The adapter tests use a fake: they prove the identity, order and result of each
  call, not real privileges, locking or nested pipelines.
- **`al_resolution.al_ispublished`** exists in DEV (verified in `CF-FIX-04` / `2026-12-29`) and is synced in `CaseFlow/contracts/dataverse/caseflow.yaml` (`G0-03`).
- **`al_sourcechannel` stamping** applies to every holder of `CaseFlow - Portal & Integration` or `Portal Application User`, including flow and
  integration identities.
- **`ExpectedRowVersion` / `CurrentRowVersion` / `WorkItemId`** are additive proposals still awaiting approval
  (`KB-US-04.1-R01`).
- **`ExecutePrivilegeName`** for `al_AssignCaseWork` (`G-15`) has no agreed value.
- **`al_ReviewWorkReport`** (US-04.4 section 3.3, **Gate 1 approved `2026-12-29`**). Recorded choices: a returned
  report stays Submitted (not Superseded), the work item must be Submitted, the actor channel of its history is
  Model-driven App, and a report takes a single review.
- **`al_PublishResolution`**: a request type that requires review (`al_requiresreview`) is checked through the
  Accepted work items, not per report; the actor channel of the history is Model-driven App.
- **US-04.2 is not complete.** Not implemented: `al_assignmentrule`, `al_statushistory`,
  `al_informationrequest`/`al_informationresponse` and `al_requesttype`; the PreValidation (10) stage of the
  matrix; the work-item-to-request check of an assignment (enforced by `al_AssignCaseWork` itself); cycle
  detection in `al_supersedesreportid`/`al_supersedesresolutionid`.
- **Spec differences recorded:** Delete of `al_workitem` is refused unless it is `Pending` (the
  matrix asks to refuse it when reports or assignments exist, which the Restrict relationships already do); the
  System Administrator Delete exemption is approved for DEV test-data hygiene only (pre-PROD review against RN-23 required).
- **`Administrator`** and System Administrator can `Submit`, `Close` and assign, as in DEV, although the matrix of
  `RequestTransitionEngine` lists no transitions for them. Which one is right is still an open decision.
