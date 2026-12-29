#!/usr/bin/env python3
"""Offline checks and registration plan for the CaseFlow.Plugins Dataverse assembly (CF-D1-002).

Python 3.10+, standard library only.

  --check-token DLL  Read the strong-name public key token from the assembly metadata (pure Python
                     PE/ECMA-335 reader) and exit 1 unless the assembly is strong-name signed with
                     PublicKeyToken=7721c60528b681d1, the key the assembly was registered with in DEV.
  --dry-run          Print the idempotent registration plan. Reads nothing remote, changes nothing.
  --apply            Phase B, DEV only. Applies the plan and can be run again: creates what is missing,
                     updates the assembly in place and reports other differences without changing them.
                     Before the first write it requires all of these:
                       - the DLL passes --check-token
                       - --confirm-env DEV
                       - CASEFLOW_DATAVERSE_URL, the https URL of the DEV environment
                       - an Azure CLI session (az login) that can get a token for that URL
                       - CASEFLOW_DEV_ORGANIZATION_ID equal to the OrganizationId that answers, and that
                         organization has the friendly name DEV

Exit codes: 0 success, 1 check failed, apply failed or differences left, 2 usage error or refused.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

EXPECTED_TOKEN = "7721c60528b681d1"
ASSEMBLY_NAME = "CaseFlow.Plugins"
SOLUTION = "CaseFlow"
DEFAULT_DLL = Path(__file__).resolve().parent.parent / "src" / "CaseFlow.Plugins" / "bin" / "Release" / "net462" / "CaseFlow.Plugins.dll"

COMIMAGE_FLAGS_STRONGNAMESIGNED = 0x8


class MetadataError(Exception):
    """The file is not a readable .NET assembly."""


# ---------------------------------------------------------------------------------------------------
# Minimal ECMA-335 reader: PE -> CLI header -> metadata root -> #~ tables -> Assembly row (table 0x20).

# Table numbers used by simple and coded indexes.
T_MODULE, T_TYPEREF, T_TYPEDEF, T_FIELD, T_METHODDEF, T_PARAM = 0x00, 0x01, 0x02, 0x04, 0x06, 0x08
T_INTERFACEIMPL, T_MEMBERREF, T_DECLSECURITY, T_STANDALONESIG = 0x09, 0x0A, 0x0E, 0x11
T_EVENT, T_PROPERTY, T_MODULEREF, T_TYPESPEC, T_ASSEMBLY = 0x14, 0x17, 0x1A, 0x1B, 0x20
T_ASSEMBLYREF, T_FILE, T_EXPORTEDTYPE, T_MANIFESTRESOURCE = 0x23, 0x26, 0x27, 0x28
T_GENERICPARAM, T_METHODSPEC, T_GENERICPARAMCONSTRAINT = 0x2A, 0x2B, 0x2C

CODED = {
    "TypeDefOrRef": (2, [T_TYPEDEF, T_TYPEREF, T_TYPESPEC]),
    "HasConstant": (2, [T_FIELD, T_PARAM, T_PROPERTY]),
    "HasCustomAttribute": (5, [
        T_METHODDEF, T_FIELD, T_TYPEREF, T_TYPEDEF, T_PARAM, T_INTERFACEIMPL, T_MEMBERREF, T_MODULE,
        T_DECLSECURITY, T_PROPERTY, T_EVENT, T_STANDALONESIG, T_MODULEREF, T_TYPESPEC, T_ASSEMBLY,
        T_ASSEMBLYREF, T_FILE, T_EXPORTEDTYPE, T_MANIFESTRESOURCE, T_GENERICPARAM,
        T_GENERICPARAMCONSTRAINT, T_METHODSPEC]),
    "HasFieldMarshal": (1, [T_FIELD, T_PARAM]),
    "HasDeclSecurity": (2, [T_TYPEDEF, T_METHODDEF, T_ASSEMBLY]),
    "MemberRefParent": (3, [T_TYPEDEF, T_TYPEREF, T_MODULEREF, T_METHODDEF, T_TYPESPEC]),
    "HasSemantics": (1, [T_EVENT, T_PROPERTY]),
    "MethodDefOrRef": (1, [T_METHODDEF, T_MEMBERREF]),
    "MemberForwarded": (1, [T_FIELD, T_METHODDEF]),
    "CustomAttributeType": (3, [T_METHODDEF, T_MEMBERREF]),
    "ResolutionScope": (2, [T_MODULE, T_MODULEREF, T_ASSEMBLYREF, T_TYPEREF]),
}

# Column layouts of tables 0x00..0x1F (everything stored before Assembly). Kinds: 2/4 = fixed width,
# "S"/"G"/"B" = string/guid/blob heap index, ("T", n) = simple index, ("C", name) = coded index.
SCHEMAS = {
    0x00: [2, "S", "G", "G", "G"],
    0x01: [("C", "ResolutionScope"), "S", "S"],
    0x02: [4, "S", "S", ("C", "TypeDefOrRef"), ("T", T_FIELD), ("T", T_METHODDEF)],
    0x03: [("T", T_FIELD)],
    0x04: [2, "S", "B"],
    0x05: [("T", T_METHODDEF)],
    0x06: [4, 2, 2, "S", "B", ("T", T_PARAM)],
    0x07: [("T", T_PARAM)],
    0x08: [2, 2, "S"],
    0x09: [("T", T_TYPEDEF), ("C", "TypeDefOrRef")],
    0x0A: [("C", "MemberRefParent"), "S", "B"],
    0x0B: [2, ("C", "HasConstant"), "B"],
    0x0C: [("C", "HasCustomAttribute"), ("C", "CustomAttributeType"), "B"],
    0x0D: [("C", "HasFieldMarshal"), "B"],
    0x0E: [2, ("C", "HasDeclSecurity"), "B"],
    0x0F: [2, 4, ("T", T_TYPEDEF)],
    0x10: [4, ("T", T_FIELD)],
    0x11: ["B"],
    0x12: [("T", T_TYPEDEF), ("T", T_EVENT)],
    0x13: [("T", T_EVENT)],
    0x14: [2, "S", ("C", "TypeDefOrRef")],
    0x15: [("T", T_TYPEDEF), ("T", T_PROPERTY)],
    0x16: [("T", T_PROPERTY)],
    0x17: [2, "S", "B"],
    0x18: [2, ("T", T_METHODDEF), ("C", "HasSemantics")],
    0x19: [("T", T_TYPEDEF), ("C", "MethodDefOrRef"), ("C", "MethodDefOrRef")],
    0x1A: ["S"],
    0x1B: ["B"],
    0x1C: [2, ("C", "MemberForwarded"), "S", ("T", T_MODULEREF)],
    0x1D: [4, ("T", T_FIELD)],
    0x1E: [4, 4],
    0x1F: [4],
}


def _u16(data: bytes, offset: int) -> int:
    return struct.unpack_from("<H", data, offset)[0]


def _u32(data: bytes, offset: int) -> int:
    return struct.unpack_from("<I", data, offset)[0]


def _rva_to_offset(sections: list[tuple[int, int, int, int]], rva: int) -> int:
    for virtual_address, virtual_size, raw_pointer, raw_size in sections:
        if virtual_address <= rva < virtual_address + max(virtual_size, raw_size):
            return rva - virtual_address + raw_pointer
    raise MetadataError("RVA outside every section")


def read_assembly_identity(path: Path) -> dict:
    """Return name, version, public key token and signature flag from the assembly metadata."""
    data = path.read_bytes()
    try:
        if data[:2] != b"MZ":
            raise MetadataError("not a PE file")
        pe = _u32(data, 0x3C)
        if data[pe:pe + 4] != b"PE\0\0":
            raise MetadataError("missing PE signature")
        coff = pe + 4
        section_count = _u16(data, coff + 2)
        optional_size = _u16(data, coff + 16)
        optional = coff + 20
        magic = _u16(data, optional)
        directories = optional + (96 if magic == 0x10B else 112 if magic == 0x20B else -1)
        if directories < optional:
            raise MetadataError("unknown optional header")
        cli_rva = _u32(data, directories + 14 * 8)
        if cli_rva == 0:
            raise MetadataError("not a .NET assembly (no CLI header)")

        sections = []
        table = optional + optional_size
        for i in range(section_count):
            s = table + i * 40
            sections.append((_u32(data, s + 12), _u32(data, s + 8), _u32(data, s + 20), _u32(data, s + 16)))

        cli = _rva_to_offset(sections, cli_rva)
        metadata = _rva_to_offset(sections, _u32(data, cli + 8))
        cli_flags = _u32(data, cli + 16)
        strong_name_size = _u32(data, cli + 36)

        if _u32(data, metadata) != 0x424A5342:
            raise MetadataError("bad metadata signature")
        version_length = _u32(data, metadata + 12)
        cursor = metadata + 16 + version_length + 2
        stream_count = _u16(data, cursor)
        cursor += 2
        streams = {}
        for _ in range(stream_count):
            offset, size = _u32(data, cursor), _u32(data, cursor + 4)
            end = data.index(b"\0", cursor + 8)
            name = data[cursor + 8:end].decode("ascii")
            streams[name] = (metadata + offset, size)
            cursor = cursor + 8 + ((end - (cursor + 8)) // 4 + 1) * 4

        tables_offset, _ = streams.get("#~") or streams.get("#-") or (None, None)
        if tables_offset is None:
            raise MetadataError("no metadata tables stream")
        heap_sizes = data[tables_offset + 6]
        valid = struct.unpack_from("<Q", data, tables_offset + 8)[0]
        cursor = tables_offset + 24
        rows = [0] * 64
        for number in range(64):
            if valid >> number & 1:
                rows[number] = _u32(data, cursor)
                cursor += 4
        if heap_sizes & 0x40:
            cursor += 4  # extra data

        string_size = 4 if heap_sizes & 0x1 else 2
        guid_size = 4 if heap_sizes & 0x2 else 2
        blob_size = 4 if heap_sizes & 0x4 else 2

        def width(kind) -> int:
            if isinstance(kind, int):
                return kind
            if kind == "S":
                return string_size
            if kind == "G":
                return guid_size
            if kind == "B":
                return blob_size
            if kind[0] == "T":
                return 2 if rows[kind[1]] < 0x10000 else 4
            bits, targets = CODED[kind[1]]
            return 2 if max(rows[t] for t in targets) < (1 << (16 - bits)) else 4

        for number in range(T_ASSEMBLY):
            if rows[number]:
                if number not in SCHEMAS:
                    raise MetadataError(f"unexpected metadata table 0x{number:02x}")
                cursor += rows[number] * sum(width(k) for k in SCHEMAS[number])
        if not rows[T_ASSEMBLY]:
            raise MetadataError("no Assembly row (module, not an assembly)")

        def index(kind, at: int) -> int:
            return _u16(data, at) if width(kind) == 2 else _u32(data, at)

        cursor += 4  # HashAlgId
        version = struct.unpack_from("<4H", data, cursor)
        cursor += 8 + 4  # version + flags
        key_index = index("B", cursor)
        cursor += blob_size
        name_index = index("S", cursor)

        blob_offset, _ = streams["#Blob"]
        strings_offset, _ = streams["#Strings"]
        public_key = _read_blob(data, blob_offset + key_index) if key_index else b""
        name_start = strings_offset + name_index
        name = data[name_start:data.index(b"\0", name_start)].decode("utf-8")
    except (struct.error, IndexError, ValueError, KeyError) as error:
        raise MetadataError(f"unreadable metadata ({error.__class__.__name__})") from error

    token = hashlib.sha1(public_key).digest()[-8:][::-1].hex() if public_key else ""
    return {
        "name": name,
        "version": ".".join(str(v) for v in version),
        "public_key_token": token,
        "strong_name_signed": bool(cli_flags & COMIMAGE_FLAGS_STRONGNAMESIGNED) and strong_name_size > 0,
    }


def _read_blob(data: bytes, offset: int) -> bytes:
    first = data[offset]
    if first & 0x80 == 0:
        length, start = first, offset + 1
    elif first & 0xC0 == 0x80:
        length, start = (first & 0x3F) << 8 | data[offset + 1], offset + 2
    else:
        length = (first & 0x1F) << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]
        start = offset + 4
    return data[start:start + length]


def check_token(dll: Path) -> tuple[bool, str]:
    """Fail closed: anything other than a signed CaseFlow.Plugins with the expected token is a failure."""
    if not dll.is_file():
        return False, f"FAIL: assembly not found: {dll}"
    try:
        identity = read_assembly_identity(dll)
    except MetadataError as error:
        return False, f"FAIL: {dll.name}: {error}"

    summary = f"{identity['name']} {identity['version']} PublicKeyToken={identity['public_key_token'] or 'null'}"
    if not identity["public_key_token"]:
        return False, f"FAIL: {summary}: unsigned. Build with the private CaseFlow.Plugins.snk before any DEV upload."
    if not identity["strong_name_signed"]:
        return False, f"FAIL: {summary}: public key present but not strong-name signed (delay-signed?)."
    if identity["public_key_token"] != EXPECTED_TOKEN:
        return False, f"FAIL: {summary}: expected PublicKeyToken={EXPECTED_TOKEN}; DEV would reject the update."
    if identity["name"] != ASSEMBLY_NAME:
        return False, f"FAIL: {summary}: expected assembly name {ASSEMBLY_NAME}."
    return True, f"OK: {summary}"


# ---------------------------------------------------------------------------------------------------
# Registration spec, shared by --dry-run and --apply. customapi request/response parameter Type codes:
# 0 Boolean, 1 DateTime, 7 Integer, 10 String, 12 Guid. Step stage 20 = PreOperation, mode 0 = synchronous.

TYPE_NAMES = {0: "Boolean", 1: "DateTime", 7: "Integer", 10: "String", 12: "Guid"}

# request: (uniquename, type, isoptional); response: (uniquename, type).
CUSTOM_APIS = [
    {
        "uniquename": "al_AssignCaseWork",
        "plugintype": "CaseFlow.Plugins.AssignCaseWork",
        "displayname": "AL Assign Case Work",
        "description": "Creates an assignment with consistent history and ownership (US-04.3). Idempotent by AssignmentKey.",
        "request": [
            ("RequestId", 12, False),
            ("AssignmentRole", 7, False),
            ("AssigneeUserId", 12, True),
            ("AssigneeTeamId", 12, True),
            ("WorkItemId", 12, True),
            ("Reason", 10, True),
            ("AssignmentKey", 10, True),
            ("CorrelationId", 10, True),
            ("ActorChannel", 7, True),
        ],
        "response": [("AssignmentId", 12), ("Outcome", 10), ("Sequence", 7), ("SupersededCount", 7)],
    },
    {
        "uniquename": "al_TransitionRequestStatus",
        "plugintype": "CaseFlow.Plugins.TransitionRequestStatus",
        "displayname": "AL Transition Request Status",
        "description": "Controlled al_request transition with status history (US-04.1). Idempotent by OperationKey.",
        "request": [
            ("RequestId", 12, False),
            ("TargetStatus", 7, False),
            ("Action", 10, False),
            ("Reason", 10, True),
            ("ActorChannel", 7, False),
            ("OperationKey", 10, False),
            ("CorrelationId", 10, True),
            ("ExpectedRowVersion", 10, True),
            ("WorkItemId", 12, True),
        ],
        "response": [
            ("Success", 0),
            ("PreviousStatus", 7),
            ("CurrentStatus", 7),
            ("WasDuplicate", 0),
            ("StatusHistoryId", 12),
            ("CurrentRowVersion", 10),
        ],
    },
    {
        "uniquename": "al_SubmitWorkReport",
        "plugintype": "CaseFlow.Plugins.SubmitWorkReport",
        "displayname": "AL Submit Work Report",
        "description": "Submits a draft work report with versioning (US-04.4). Idempotent by ClientOperationId.",
        "request": [("WorkReportId", 12, False), ("ClientOperationId", 10, True), ("CorrelationId", 10, True)],
        "response": [("Success", 0), ("WorkReportId", 12), ("VersionNumber", 7), ("WasDuplicate", 0)],
    },
    {
        # US-04.4 section 3.3: contract still a [PROPUESTA] pending Gate 1.
        "uniquename": "al_ReviewWorkReport",
        "plugintype": "CaseFlow.Plugins.ReviewWorkReport",
        "displayname": "AL Review Work Report",
        "description": "Accepts or returns a submitted work report and moves the request (US-04.4). Idempotent per report.",
        "request": [
            ("WorkReportId", 12, False),
            ("ReviewDecision", 7, False),
            ("Comments", 10, False),
            ("ReturnReason", 10, True),
            ("OperationKey", 10, False),
            ("CorrelationId", 10, True),
        ],
        "response": [("Success", 0), ("ReviewId", 12), ("WorkItemStatus", 7), ("RequestStatus", 7), ("WasDuplicate", 0)],
    },
    {
        "uniquename": "al_PublishResolution",
        "plugintype": "CaseFlow.Plugins.PublishResolution",
        "displayname": "AL Publish Resolution",
        "description": "Publishes the final decision of a request and resolves it (US-04.5). Idempotent by OperationKey.",
        "request": [
            ("RequestId", 12, False),
            ("Decision", 7, False),
            ("Reason", 10, False),
            ("PublicMessage", 10, False),
            ("InternalNotes", 10, True),
            ("EffectiveFrom", 1, True),
            ("EffectiveTo", 1, True),
            ("OperationKey", 10, False),
            ("CorrelationId", 10, True),
        ],
        "response": [("Success", 0), ("ResolutionId", 12), ("VersionNumber", 7), ("WasDuplicate", 0)],
    },
]

VALIDATE_REQUEST = "CaseFlow.Plugins.ValidateRequest"
REQUEST_TABLE = "al_request"

PRE_IMAGE_COLUMNS = [
    "al_requeststatus", "ownerid", "al_requesttypeid", "al_applicantcontactid", "al_submittedon",
    "al_resolvedon", "al_closedon", "al_sourcechannel", "statecode",
]

# US-04.2 validation steps: (plug-in type, table, pre-image attributes for Update and Delete).
# Update has no filtering attributes: the post-resolution and post-submit locks apply to every column, and Assign and
# SetState reach Update as ownerid and statecode.
# Phase 1 covers tables whose Custom APIs exist in DEV. Phase 2 (al_review, al_resolution) would leave no way to
# record a review or a resolution until al_ReviewWorkReport and al_PublishResolution are registered, so it is only
# planned with --with-review-resolution.
VALIDATIONS = [
    (VALIDATE_REQUEST, REQUEST_TABLE, PRE_IMAGE_COLUMNS, 1),
    ("CaseFlow.Plugins.ValidateWorkItem", "al_workitem", ["al_workitemstatus", "al_requestid"], 1),
    ("CaseFlow.Plugins.ValidateWorkReport", "al_workreport", ["al_reportstatus", "al_workitemid"], 1),
    ("CaseFlow.Plugins.ValidateAssignment", "al_assignment",
     ["al_assigneeuserid", "al_assigneeteamid", "al_assignmentrole", "al_workitemid"], 1),
    ("CaseFlow.Plugins.ValidateReview", "al_review", ["al_reviewdecision"], 2),
    ("CaseFlow.Plugins.ValidateResolution", "al_resolution", ["al_ispublished"], 2),
]


def steps(with_review_resolution: bool = False) -> list[dict]:
    """PreOperation steps in registration order. Every Custom API above must be right before any of these exist."""
    result = []
    for plugintype, table, image_columns, phase in VALIDATIONS:
        if phase == 2 and not with_review_resolution:
            continue
        image = {"entityalias": "PreImage", "attributes": ",".join(image_columns)}
        for message in ("Create", "Update", "Delete"):
            result.append({"plugintype": plugintype, "table": table, "message": message, "filteringattributes": None,
                           "preimage": None if message == "Create" else image})
    return result


STEPS = steps()


def _type_label(code: int) -> str:
    return f"{TYPE_NAMES[code]} ({code})"


def build_plan(execute_privilege_name: str | None, with_review_resolution: bool = False) -> list[dict]:
    plan = [{
        "action": "update pluginassembly content",
        "match": {"name": ASSEMBLY_NAME, "publickeytoken": EXPECTED_TOKEN, "solution": SOLUTION},
        "rule": "update in place only; never create a second assembly or delete plugin types",
    }]
    for api in CUSTOM_APIS:
        plan.append({"action": "create plugintype if missing", "match": {"typename": api["plugintype"]}})
        plan.append({
            "action": "create customapi if missing, and each missing parameter",
            "match": {"uniquename": api["uniquename"]},
            "values": {
                "bindingtype": "Global (0)",
                "isfunction": False,
                "isprivate": False,
                "allowedcustomprocessingsteptype": "None (0)",
                "plugintypeid": api["plugintype"],
                "solution": SOLUTION,
            },
            "requestparameters": [
                {"uniquename": n, "type": _type_label(t), "isoptional": o} for n, t, o in api["request"]
            ],
            "responseproperties": [{"uniquename": n, "type": _type_label(t)} for n, t in api["response"]],
        })
    plan.append({
        "action": "set customapi executeprivilegename" if execute_privilege_name else "skip customapi executeprivilegename",
        "match": {"uniquename": "al_AssignCaseWork"},
        "value": execute_privilege_name or "UNDECIDED: pass --execute-privilege-name (G-15)",
    })
    # Last: once these steps exist, only the Custom APIs above can write the server-owned columns.
    planned_types = []
    for step in steps(with_review_resolution):
        if step["plugintype"] not in planned_types:
            planned_types.append(step["plugintype"])
            plan.append({"action": "create plugintype if missing", "match": {"typename": step["plugintype"]}})
        values = {"stage": "PreOperation (20)", "mode": "Synchronous (0)", "rank": 1, "solution": SOLUTION,
                  "filteringattributes": step["filteringattributes"] or "none (every column)"}
        if step["preimage"]:
            values["preimage"] = step["preimage"]
        plan.append({
            "action": "create sdkmessageprocessingstep if missing; update filteringattributes and image attributes in place",
            "match": {"plugintype": step["plugintype"], "message": step["message"], "entity": step["table"]},
            "values": values,
        })
    if not with_review_resolution:
        plan.append({"action": "skip al_review and al_resolution steps",
                     "value": "pass --with-review-resolution once al_ReviewWorkReport and al_PublishResolution exist"})
    return plan


# ---------------------------------------------------------------------------------------------------
# --apply (DEV only)

URL_VARIABLE = "CASEFLOW_DATAVERSE_URL"
ORGANIZATION_VARIABLE = "CASEFLOW_DEV_ORGANIZATION_ID"
DEV_FRIENDLY_NAME = "DEV"

# Only Dataverse hosts: the access token is sent to this address.
DATAVERSE_URL = re.compile(r"https://[a-z0-9-]+\.crm[0-9]*\.dynamics\.com", re.IGNORECASE)


class Refused(Exception):
    """A gate was not satisfied. Nothing was changed."""


class ApplyError(Exception):
    """Dataverse rejected a call, or its state is not what the plan expects."""


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """A redirect would forward the access token to another address."""

    def redirect_request(self, *args, **kwargs):
        return None


class Dataverse:
    """Minimal Web API client. Writes go into the CaseFlow solution."""

    def __init__(self, url: str, token: str):
        self._api = f"{url}/api/data/v9.2/"
        self._token = token
        self._opener = urllib.request.build_opener(_NoRedirect)

    def rows(self, table: str, select: str, condition: str) -> list[dict]:
        query = urllib.parse.quote(f"$select={select}&$filter={condition}", safe="=&$,()'")
        return self._call("GET", f"{table}?{query}")["value"]

    def get(self, path: str) -> dict:
        return self._call("GET", urllib.parse.quote(path, safe="=@()'?/."))

    def create(self, table: str, id_column: str, body: dict) -> str:
        return self._call("POST", table, body)[id_column]

    def update(self, table: str, row_id: str, body: dict) -> None:
        # If-Match: * makes it an update only; without it a PATCH may create the row.
        self._call("PATCH", f"{table}({row_id})", body, {"If-Match": "*"})

    def _call(self, method: str, path: str, body: dict | None = None, extra: dict | None = None) -> dict:
        headers = {
            "Authorization": f"Bearer {self._token}",
            "Accept": "application/json",
            "OData-Version": "4.0",
            "OData-MaxVersion": "4.0",
        }
        if body is not None:
            headers["Content-Type"] = "application/json"
            headers["MSCRM.SolutionUniqueName"] = SOLUTION
        if method == "POST":
            headers["Prefer"] = "return=representation"
        headers.update(extra or {})
        data = None if body is None else json.dumps(body).encode()
        request = urllib.request.Request(self._api + path, data=data, method=method, headers=headers)
        target = path.split("?")[0].split("(")[0]
        try:
            with self._opener.open(request, timeout=300) as response:
                raw = response.read()
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", "replace")[:600]
            raise ApplyError(f"{method} {target} -> HTTP {error.code}: {detail}") from error
        except OSError as error:
            raise ApplyError(f"{method} {target} -> {error}. If this was a write, its outcome is unknown.") from error
        return json.loads(raw) if raw else {}


def _target_from_environment() -> tuple[str, uuid.UUID]:
    url = os.environ.get(URL_VARIABLE, "").strip().rstrip("/")
    if not DATAVERSE_URL.fullmatch(url):
        raise Refused(f"set {URL_VARIABLE} to the https URL of the DEV Dataverse environment.")
    try:
        organization = uuid.UUID(os.environ.get(ORGANIZATION_VARIABLE, "").strip())
    except ValueError:
        raise Refused(f"set {ORGANIZATION_VARIABLE} to the OrganizationId of DEV ('pac org who').") from None
    return url, organization


def _azure_token(url: str) -> str:
    az = shutil.which("az")  # az.cmd on Windows, which subprocess does not find by itself
    if az is None:
        raise Refused("Azure CLI (az) not found.")
    result = subprocess.run(
        [az, "account", "get-access-token", "--resource", url, "--query", "accessToken", "-o", "tsv"],
        capture_output=True, text=True, check=False)
    token = result.stdout.strip()
    if result.returncode != 0 or not token:
        raise Refused("no Azure CLI token for the environment. Run 'az login' first.")
    return token


def _require_dev(dataverse: Dataverse, organization: uuid.UUID) -> None:
    """The organization that answers must be DEV, whatever the URL says."""
    try:
        detail = dataverse.get(
            "RetrieveCurrentOrganization(AccessType=@p)?@p=Microsoft.Dynamics.CRM.EndpointAccessType'Default'")["Detail"]
        actual, name = uuid.UUID(detail["OrganizationId"]), detail["FriendlyName"]
    except (ApplyError, KeyError, TypeError, ValueError) as error:
        raise Refused(f"the organization could not be verified ({error}).") from error
    if actual != organization:
        raise Refused(f"the connected OrganizationId does not match {ORGANIZATION_VARIABLE}.")
    if name != DEV_FRIENDLY_NAME:
        raise Refused(f"the connected organization is not named {DEV_FRIENDLY_NAME}.")


def _single(rows: list[dict], what: str) -> dict | None:
    if len(rows) > 1:
        raise ApplyError(f"{what}: {len(rows)} rows found, expected one. Resolve the duplicate by hand.")
    return rows[0] if rows else None


def _required(rows: list[dict], what: str) -> dict:
    row = _single(rows, what)
    if row is None:
        raise ApplyError(f"{what}: not found.")
    return row


class Registration:
    """Applies the plan. Creates what is missing; existing rows that differ are reported as drift, not changed."""

    def __init__(self, dataverse: Dataverse, with_review_resolution: bool = False):
        self._dv = dataverse
        self._with_review_resolution = with_review_resolution
        self.drift: list[str] = []

    def run(self, dll: Path, execute_privilege_name: str | None) -> None:
        assembly_id = self._update_assembly(dll)
        for api in CUSTOM_APIS:
            self._ensure_api(api, self._ensure_type(assembly_id, api["plugintype"]))
        if execute_privilege_name:
            self._set_execute_privilege("al_AssignCaseWork", execute_privilege_name)
        if self.drift:
            # The steps close every other route to the server-owned columns, so the APIs must be right first.
            print("SKIPPED  validation steps, until the differences are resolved")
            return
        type_ids: dict[str, str] = {}
        for step in steps(self._with_review_resolution):
            if step["plugintype"] not in type_ids:
                type_ids[step["plugintype"]] = self._ensure_type(assembly_id, step["plugintype"])
            self._ensure_step(type_ids[step["plugintype"]], step)

    def _update_assembly(self, dll: Path) -> str:
        row = _required(self._dv.rows("pluginassemblies", "pluginassemblyid,publickeytoken", f"name eq '{ASSEMBLY_NAME}'"),
                        f"pluginassembly {ASSEMBLY_NAME}")
        if (row.get("publickeytoken") or "").lower() != EXPECTED_TOKEN:
            raise ApplyError("the registered assembly has another PublicKeyToken.")
        content = base64.b64encode(dll.read_bytes()).decode("ascii")
        self._dv.update("pluginassemblies", row["pluginassemblyid"], {"content": content})
        print(f"updated  pluginassembly {ASSEMBLY_NAME}")
        return row["pluginassemblyid"]

    def _ensure_type(self, assembly_id: str, typename: str) -> str:
        row = _single(self._dv.rows("plugintypes", "plugintypeid",
                                    f"typename eq '{typename}' and _pluginassemblyid_value eq {assembly_id}"), typename)
        if row:
            print(f"exists   plugintype {typename}")
            return row["plugintypeid"]
        type_id = self._dv.create("plugintypes", "plugintypeid", {
            "typename": typename, "name": typename, "friendlyname": typename.rsplit(".", 1)[-1],
            "pluginassemblyid@odata.bind": f"/pluginassemblies({assembly_id})"})
        print(f"created  plugintype {typename}")
        return type_id

    def _ensure_api(self, api: dict, type_id: str) -> None:
        name = api["uniquename"]
        expected = {"bindingtype": 0, "isfunction": False, "isprivate": False, "allowedcustomprocessingsteptype": 0}
        row = _single(self._dv.rows("customapis", ",".join(["customapiid", "_plugintypeid_value", *expected]),
                                    f"uniquename eq '{name}'"), name)
        if row:
            api_id = row["customapiid"]
            self._compare(f"customapi {name}", row, {**expected, "_plugintypeid_value": type_id})
        else:
            api_id = self._dv.create("customapis", "customapiid", {
                "uniquename": name, "name": name, "displayname": api["displayname"], "description": api["description"],
                **expected, "PluginTypeId@odata.bind": f"/plugintypes({type_id})"})
            print(f"created  customapi {name}")
        self._ensure_parameters("customapirequestparameters", "customapirequestparameterid", name, api_id,
                                {n: {"type": t, "isoptional": o} for n, t, o in api["request"]})
        self._ensure_parameters("customapiresponseproperties", "customapiresponsepropertyid", name, api_id,
                                {n: {"type": t} for n, t in api["response"]})

    def _ensure_parameters(self, table: str, id_column: str, api: str, api_id: str, parameters: dict[str, dict]) -> None:
        columns = next(iter(parameters.values()))
        existing = {row["uniquename"]: row for row in self._dv.rows(
            table, ",".join(["uniquename", *columns]), f"_customapiid_value eq {api_id}")}
        for name, values in parameters.items():
            if name in existing:
                self._compare(f"{table} {api}.{name}", existing[name], values)
                continue
            self._dv.create(table, id_column, {
                "uniquename": name, "name": f"{api}.{name}", "displayname": name, "description": f"{name} of {api}.",
                **values, "CustomAPIId@odata.bind": f"/customapis({api_id})"})
            print(f"created  {table} {api}.{name}")
        for name in sorted(existing.keys() - parameters.keys()):
            self._report(f"{table} {api}.{name}: registered but not in the plan")

    def _set_execute_privilege(self, api: str, privilege: str) -> None:
        row = _required(self._dv.rows("customapis", "customapiid,executeprivilegename", f"uniquename eq '{api}'"), api)
        if row.get("executeprivilegename") == privilege:
            print(f"exists   executeprivilegename of {api}")
            return
        self._dv.update("customapis", row["customapiid"], {"executeprivilegename": privilege})
        print(f"updated  executeprivilegename of {api}")

    def _ensure_step(self, type_id: str, step: dict) -> None:
        table = step["table"]
        label = f"{step['plugintype']}: {step['message']} of {table}"
        message = _required(self._dv.rows("sdkmessages", "sdkmessageid", f"name eq '{step['message']}'"),
                            f"sdkmessage {step['message']}")["sdkmessageid"]
        message_filter = _required(self._dv.rows(
            "sdkmessagefilters", "sdkmessagefilterid",
            f"primaryobjecttypecode eq '{table}' and _sdkmessageid_value eq {message}"),
            f"sdkmessagefilter {label}")["sdkmessagefilterid"]

        expected = {"stage": 20, "mode": 0, "rank": 1, "filteringattributes": step["filteringattributes"]}
        row = _single(self._dv.rows(
            "sdkmessageprocessingsteps", ",".join(["sdkmessageprocessingstepid", "statecode", *expected]),
            f"_eventhandler_value eq {type_id} and _sdkmessagefilterid_value eq {message_filter}"), label)
        if row:
            step_id = row["sdkmessageprocessingstepid"]
            # The plan owns the filter: widening it (US-04.2) is applied, not reported.
            if self._normal("filteringattributes", row.get("filteringattributes")) != \
                    self._normal("filteringattributes", step["filteringattributes"]):
                self._dv.update("sdkmessageprocessingsteps", step_id, {"filteringattributes": step["filteringattributes"]})
                print(f"updated  filteringattributes of step {label}")
                row = {**row, "filteringattributes": step["filteringattributes"]}
            self._compare(f"step {label}", row, {**expected, "statecode": 0})
        else:
            step_id = self._dv.create("sdkmessageprocessingsteps", "sdkmessageprocessingstepid", {
                "name": label, **expected, "supporteddeployment": 0, "asyncautodelete": False,
                "sdkmessageid@odata.bind": f"/sdkmessages({message})",
                "sdkmessagefilterid@odata.bind": f"/sdkmessagefilters({message_filter})",
                "eventhandler_plugintype@odata.bind": f"/plugintypes({type_id})"})
            print(f"created  step {label}")

        if step["preimage"]:
            self._ensure_image(step_id, label, step["preimage"])

    def _ensure_image(self, step_id: str, label: str, image: dict) -> None:
        expected = {"imagetype": 0, "attributes": image["attributes"]}
        alias = image["entityalias"]
        row = _single(self._dv.rows(
            "sdkmessageprocessingstepimages", ",".join(["sdkmessageprocessingstepimageid", *expected]),
            f"_sdkmessageprocessingstepid_value eq {step_id} and entityalias eq '{alias}'"), f"image of {label}")
        if row:
            if self._normal("attributes", row.get("attributes")) != self._normal("attributes", image["attributes"]):
                self._dv.update("sdkmessageprocessingstepimages", row["sdkmessageprocessingstepimageid"],
                                {"attributes": image["attributes"]})
                print(f"updated  attributes of image of {label}")
                row = {**row, "attributes": image["attributes"]}
            self._compare(f"image of {label}", row, expected)
            return
        self._dv.create("sdkmessageprocessingstepimages", "sdkmessageprocessingstepimageid", {
            "name": alias, "entityalias": alias, "messagepropertyname": "Target", **expected,
            "sdkmessageprocessingstepid@odata.bind": f"/sdkmessageprocessingsteps({step_id})"})
        print(f"created  image of {label}")

    def _compare(self, what: str, row: dict, expected: dict) -> None:
        different = [column for column, value in expected.items()
                     if self._normal(column, row.get(column)) != self._normal(column, value)]
        if different:
            self._report(f"{what}: {', '.join(different)}")
        else:
            print(f"exists   {what}")

    @staticmethod
    def _normal(column: str, value):
        """Attribute lists have no order, and an empty one may come back as null."""
        return frozenset(filter(None, (value or "").split(","))) if column.endswith("attributes") else value

    def _report(self, difference: str) -> None:
        self.drift.append(difference)
        print(f"DRIFT    {difference}")


def apply(dll: Path, confirm_env: str | None, execute_privilege_name: str | None,
          with_review_resolution: bool = False) -> int:
    """Every gate fails closed, and all of them run before the first write."""
    ok, message = check_token(dll)
    print(message)
    if not ok:
        print("REFUSED: the assembly does not carry the DEV strong-name token. Nothing was changed.", file=sys.stderr)
        return 1
    try:
        if confirm_env != "DEV":
            raise Refused("--apply requires --confirm-env DEV (verify the target with 'pac org who' first).")
        url, organization = _target_from_environment()
        dataverse = Dataverse(url, _azure_token(url))
        _require_dev(dataverse, organization)
    except Refused as refusal:
        print(f"REFUSED: {refusal} Nothing was changed.", file=sys.stderr)
        return 2

    registration = Registration(dataverse, with_review_resolution)
    try:
        registration.run(dll, execute_privilege_name)
    except ApplyError as error:
        print(f"FAILED: {error}\nEarlier changes stay applied; --apply can be run again.", file=sys.stderr)
        return 1
    if registration.drift:
        print(f"INCOMPLETE: {len(registration.drift)} difference(s) to resolve by hand.", file=sys.stderr)
        return 1
    print("OK: DEV matches the plan.")
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--check-token", metavar="DLL", type=Path, help="verify the strong-name token (fail closed)")
    mode.add_argument("--dry-run", action="store_true", help="print the registration plan; no remote calls")
    mode.add_argument("--apply", action="store_true", help="register in DEV; see the module docstring")
    parser.add_argument("--dll", type=Path, default=DEFAULT_DLL, help="assembly for --dry-run / --apply")
    parser.add_argument("--execute-privilege-name", help="privilege for al_AssignCaseWork (not yet decided)")
    parser.add_argument("--confirm-env", help="must be DEV for --apply")
    parser.add_argument("--with-review-resolution", action="store_true",
                        help="also plan the al_review and al_resolution steps (needs their Custom APIs)")
    args = parser.parse_args(argv)

    if args.check_token is not None:
        ok, message = check_token(args.check_token)
        print(message)
        return 0 if ok else 1

    if args.dry_run:
        ok, message = check_token(args.dll)
        print(json.dumps({
            "mode": "dry-run",
            "assembly": str(args.dll),
            "token_check": message,
            "note": "nothing is read from or written to Dataverse; --apply also needs token_check OK",
            "plan": build_plan(args.execute_privilege_name, args.with_review_resolution),
        }, indent=2))
        return 0

    return apply(args.dll, args.confirm_env, args.execute_privilege_name, args.with_review_resolution)


if __name__ == "__main__":
    sys.exit(main())
