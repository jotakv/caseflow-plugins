# CaseFlow Plugins

Server-side business rules for CaseFlow (EPIC 04): a pure domain library tested offline, and the single
classic Dataverse plug-in assembly that hosts it (task `CF-D1-002`).

**Status:** Phase A (local unification) only. `AssignCaseWork` is the code deployed and tested in DEV
(US-04.3). `TransitionRequestStatus` and `ValidateRequest` are new, compile, and have **not** been registered
or run against Dataverse. Nothing in this repository has been deployed from here.

```powershell
dotnet build CaseFlow.Plugins.slnx -c Release
dotnet test tests/CaseFlow.Plugins.Tests/CaseFlow.Plugins.Tests.csproj -c Release
python scripts/register_plugins.py --dry-run
```

## Architecture

| Project | Target | Role |
|---|---|---|
| `src/CaseFlow.Plugins.Domain` | `net462;net10.0` | Pure rules, no Dataverse SDK. `net10.0` is what the tests run; `net462` proves the same sources build for the sandbox. |
| `src/CaseFlow.Plugins` | `net462` | The one DLL uploaded to Dataverse (sandbox, classic assembly, no dependent assemblies). It compiles the Domain sources in directly (`Compile Include="..\CaseFlow.Plugins.Domain\**\*.cs"`), so no second DLL or ILMerge is involved. |
| `tests/CaseFlow.Plugins.Tests` | `net10.0` | xUnit, offline. |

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
| `AssignCaseWorkContract.cs` | US-04.3 | `al_AssignCaseWork` DTOs and payload validation |
| `DomainErrors.cs` | — | `CF_ERR_*` codes, domain exception, validation result, `ErrorCategoryMapper` |

Row 15 (`Close`) starts from either `Approved` or `Rejected`, so the 15 rows cover 16 status pairs.

### Plug-in assembly (`src/CaseFlow.Plugins`)

| Type | Registration | Story |
|---|---|---|
| `PluginBase` | — | Copied verbatim from the DEV source. |
| `AssignCaseWork` | Main operation of Custom API `al_AssignCaseWork` | US-04.3. Copied verbatim from the DEV source; behaviour unchanged. |
| `TransitionRequestStatus` | Main operation of Custom API `al_TransitionRequestStatus` (unbound) | US-04.1 + US-04.6 |
| `ValidateRequest` | `al_request` Create and Update, PreOperation (20), synchronous, Update pre-image `PreImage` | US-04.2 |

### Error messages

Every refusal is an `InvalidPluginExecutionException(OperationStatus.Failed, …)` whose message starts with
the category prefix already used by `al_AssignCaseWork` and classified by the EPIC 05 flows, followed by the
domain code: `CASEFLOW_CONFLICT: CF_ERR_CONCURRENCY_CONFLICT: …`.

| `CF_ERR_*` | Prefix |
|---|---|
| `INVALID_INPUT`, `PORTAL_AUTH_NOT_CONFIGURED` | `CASEFLOW_CONTRACT` |
| `CONCURRENCY_CONFLICT`, `IDEMPOTENCY_CONFLICT` | `CASEFLOW_CONFLICT` |
| `INVALID_TRANSITION`, `UNAUTHORIZED`, `PRECONDITION_FAILED`, anything else | `CASEFLOW_FUNCTIONAL` |

## `al_TransitionRequestStatus`

Inputs: `RequestId`, `TargetStatus`, `Action`, `Reason`, `ActorChannel`, `OperationKey`, `CorrelationId`,
`ExpectedRowVersion` (optional). Outputs (US-04.1 section 3.2): `Success`, `RequestId`, `PreviousStatus`,
`CurrentStatus`, `WasDuplicate`, `StatusHistoryId`, `CurrentRowVersion`.

The adapter:

1. Takes the actor from `InitiatingUserId`; roles from `systemuserroles` and `teamroles`; teams from
   `teammembership`. `VerifiedContactId` stays null until portal identity is resolved (`KB-Q07`), which keeps
   the Power Pages route blocked.
2. Reads `al_request` with the caller's service (active only, which is also the access check), its
   `al_requesttype`, the active `al_assignment` rows and the last `al_sequence`.
3. Looks up `OperationKey` in `al_statushistory` across all requests and passes the matches to the engine.
4. Writes `al_request` with `UpdateRequest` + `ConcurrencyBehavior.IfRowVersionMatches`, then creates the
   `al_statushistory` row, both in the Custom API transaction. A replay writes nothing.
   `ConcurrencyVersionMismatch` becomes `CF_ERR_CONCURRENCY_CONFLICT`.
5. Sets `SharedVariables["CaseFlow.TrustedCustomApi"] = true` only around the `al_request` write.

Preconditions it verifies: `RequestTypeAvailable`, `RequiredFieldsPresent`, `AdditionalInfoAllowed`,
`TechnicalWorkRequired`, `NoPendingTechnicalWork` (only when the type requires no technical work),
`ActiveOfficerAssignment`, `ActiveTechnicianAssignment`, and the actor's own assignment. Flags owned by other
operations (information requests, work reports and reviews, resolutions, communications, close policy) are
never reported, so rows 4, 5, 9, 10, 12, 13, 14 and 15 are refused until US-04.4, US-04.5 and US-04.7 supply
them. That is intentional fail-closed behaviour, not a bug.

## `ValidateRequest`

A write is trusted only when the server-side `ParentContext` chain contains `al_TransitionRequestStatus`,
`al_AssignCaseWork`, `al_SubmitWorkReport`, `al_PublishResolution` or `al_RequestAdditionalInfo`. `Depth`
and caller input are never used. The `al_AssignCaseWork` entry matters: the deployed code writes
`al_requeststatus` and sets no marker, so US-04.3 keeps working once this step is registered.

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
| `--dry-run` | Prints the idempotent plan: update the assembly in place (keeping the `AssignCaseWork` `PluginTypeId`), set `ExecutePrivilegeName` on `al_AssignCaseWork` (skipped until `--execute-privilege-name` is given), create `al_TransitionRequestStatus` and its parameters, create the `ValidateRequest` steps. No remote calls. |
| `--apply` | Requires `CASEFLOW_DATAVERSE_URL`, `--confirm-env DEV` and a passing token check, then still refuses: the Dataverse writes are Phase B and not implemented. |

## `al_AssignCaseWork` contract: DEV vs Gate 0

The DEV contract prevails (CF-D1-002). The DTOs and the deployed code follow DEV: 8 inputs, `AssignmentKey`
optional, outputs `AssignmentId`, `Outcome` (`Created`/`Reused`), `Sequence`, `SupersededCount`. US-04.3 and
Gate 0 still describe `AssignmentKey` as required and return `Success`, `WasDuplicate`, `ResultCode`. That
drift is documented, not resolved here.

## Known gaps

- **Not run against Dataverse.** `TransitionRequestStatus` and `ValidateRequest` have no adapter-level tests
  (there are no SDK fakes here). The columns `al_priority`, `al_requirestechnicalwork` and
  `al_allowsadditionalinfo` come from the US-04.1 spec and have not been checked against DEV metadata.
- **`ExpectedRowVersion` / `CurrentRowVersion` / output `RequestId`** are additive proposals still awaiting
  approval (`KB-US-04.1-R01`).
- **`ExecutePrivilegeName`** for `al_AssignCaseWork` (`G-15`) has no agreed value.
- **US-04.2 is partly covered.** Not implemented: `ownerid`, parent and request-number immutability,
  post-resolution edit locks, `al_laststatuschangedon` on Create, Delete/Assign/SetState, and tables
  other than `al_request`. The pre-image is read but not yet used by any rule.
- **`Administrator`** is granted no transitions, because the matrix lists none for that role.
