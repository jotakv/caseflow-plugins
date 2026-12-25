#!/usr/bin/env python3
"""Offline checks and registration plan for the CaseFlow.Plugins Dataverse assembly (CF-D1-002).

Python 3.10+, standard library only.

  --check-token DLL  Read the strong-name public key token from the assembly metadata (pure Python
                     PE/ECMA-335 reader) and exit 1 unless the assembly is strong-name signed with
                     PublicKeyToken=7721c60528b681d1, the key the assembly was registered with in DEV.
  --dry-run          Print the idempotent registration plan. Reads nothing remote, changes nothing.
  --apply            Phase B. Refused unless CASEFLOW_DATAVERSE_URL is set, --confirm-env DEV is given
                     and the DLL passes --check-token. Even then this version only reports the plan:
                     the Dataverse writes are not implemented yet, so it never mutates an environment.

Exit codes: 0 success, 1 check failed, 2 usage error or refused.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import struct
import sys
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
# Registration plan. Dataverse type codes: customapi request/response parameter Type
# 0 Boolean, 7 Integer, 10 String, 12 Guid. Step stage 20 = PreOperation, mode 0 = synchronous.

TRANSITION_REQUEST_PARAMETERS = [
    ("RequestId", "Guid", 12, False),
    ("TargetStatus", "Integer", 7, False),
    ("Action", "String", 10, False),
    ("Reason", "String", 10, True),
    ("ActorChannel", "Integer", 7, False),
    ("OperationKey", "String", 10, False),
    ("CorrelationId", "String", 10, True),
    ("ExpectedRowVersion", "String", 10, True),  # additive, pending approval (US-04.1 KB-US-04.1-R01)
]

TRANSITION_RESPONSE_PROPERTIES = [
    ("Success", "Boolean", 0),
    ("RequestId", "Guid", 12),  # additive
    ("PreviousStatus", "Integer", 7),
    ("CurrentStatus", "Integer", 7),
    ("WasDuplicate", "Boolean", 0),
    ("StatusHistoryId", "Guid", 12),
    ("CurrentRowVersion", "String", 10),  # additive, pending approval
]

SERVER_OWNED_REQUEST_COLUMNS = [
    "al_requeststatus", "al_submittedon", "al_resolvedon", "al_closedon", "al_laststatuschangedon",
]

PRE_IMAGE_COLUMNS = [
    "al_requeststatus", "ownerid", "al_requesttypeid", "al_applicantcontactid", "al_submittedon",
    "al_resolvedon", "al_closedon", "al_sourcechannel", "statecode",
]


def build_plan(execute_privilege_name: str | None) -> list[dict]:
    plan = [
        {
            "action": "update pluginassembly content",
            "match": {"name": ASSEMBLY_NAME, "publickeytoken": EXPECTED_TOKEN, "solution": SOLUTION},
            "rule": "update in place only; never create a second assembly or delete plugin types",
        },
        {
            "action": "keep plugintype",
            "match": {"typename": "CaseFlow.Plugins.AssignCaseWork"},
            "rule": "preserve the existing PluginTypeId bound to customapi al_AssignCaseWork (US-04.3)",
        },
        {
            "action": "set customapi executeprivilegename" if execute_privilege_name else "skip customapi executeprivilegename",
            "match": {"uniquename": "al_AssignCaseWork"},
            "value": execute_privilege_name or "UNDECIDED: pass --execute-privilege-name (G-15)",
        },
        {
            "action": "create plugintype if missing",
            "match": {"typename": "CaseFlow.Plugins.TransitionRequestStatus"},
        },
        {
            "action": "create customapi if missing",
            "match": {"uniquename": "al_TransitionRequestStatus"},
            "values": {
                "bindingtype": "Global (0)",
                "isfunction": False,
                "isprivate": False,
                "allowedcustomprocessingsteptype": "None (0), pending the US-04.1 extensibility decision",
                "plugintypeid": "CaseFlow.Plugins.TransitionRequestStatus",
                "solution": SOLUTION,
            },
            "requestparameters": [
                {"uniquename": n, "type": f"{t} ({c})", "isoptional": o} for n, t, c, o in TRANSITION_REQUEST_PARAMETERS
            ],
            "responseproperties": [
                {"uniquename": n, "type": f"{t} ({c})"} for n, t, c in TRANSITION_RESPONSE_PROPERTIES
            ],
        },
        {
            "action": "create plugintype if missing",
            "match": {"typename": "CaseFlow.Plugins.ValidateRequest"},
        },
        {
            "action": "create sdkmessageprocessingstep if missing",
            "match": {"plugintype": "CaseFlow.Plugins.ValidateRequest", "message": "Create", "entity": "al_request"},
            "values": {"stage": "PreOperation (20)", "mode": "Synchronous (0)", "rank": 1, "solution": SOLUTION},
        },
        {
            "action": "create sdkmessageprocessingstep if missing",
            "match": {"plugintype": "CaseFlow.Plugins.ValidateRequest", "message": "Update", "entity": "al_request"},
            "values": {
                "stage": "PreOperation (20)",
                "mode": "Synchronous (0)",
                "rank": 1,
                "filteringattributes": ",".join(SERVER_OWNED_REQUEST_COLUMNS),
                "preimage": {"entityalias": "PreImage", "attributes": ",".join(PRE_IMAGE_COLUMNS)},
                "solution": SOLUTION,
            },
        },
    ]
    return plan


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--check-token", metavar="DLL", type=Path, help="verify the strong-name token (fail closed)")
    mode.add_argument("--dry-run", action="store_true", help="print the registration plan; no remote calls")
    mode.add_argument("--apply", action="store_true", help="Phase B (DEV only); see the module docstring")
    parser.add_argument("--dll", type=Path, default=DEFAULT_DLL, help="assembly for --dry-run / --apply")
    parser.add_argument("--execute-privilege-name", help="privilege for al_AssignCaseWork (not yet decided)")
    parser.add_argument("--confirm-env", help="must be DEV for --apply")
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
            "note": "nothing is read from or written to Dataverse; a DEV upload also needs token_check OK",
            "plan": build_plan(args.execute_privilege_name),
        }, indent=2))
        return 0

    # --apply: every gate fails closed, and the writes themselves are not implemented in this version.
    if not os.environ.get("CASEFLOW_DATAVERSE_URL", "").startswith("https://"):
        print("REFUSED: set CASEFLOW_DATAVERSE_URL (https://...) for the DEV environment.", file=sys.stderr)
        return 2
    if args.confirm_env != "DEV":
        print("REFUSED: --apply requires --confirm-env DEV (verify the target with 'pac org who' first).", file=sys.stderr)
        return 2
    ok, message = check_token(args.dll)
    print(message)
    if not ok:
        print("REFUSED: the assembly does not carry the DEV strong-name token.", file=sys.stderr)
        return 1
    print("REFUSED: Dataverse writes are not implemented in this version (Phase B pending). Nothing was changed.",
          file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main())
