#!/usr/bin/env python3
"""
Verify the signatures in patches.toml against the DLLs of an Affinity install.

Re-run this on every Affinity update BEFORE shipping patches.toml: each pattern
must match exactly once in its module, and must land on the entry of the
function it is meant for (checked for the functions that are exported).

Usage:  python verify_patch.py "C:\\path\\to\\App"
Exit 0 = safe to ship. Exit 1 = re-derive the signature.
"""
import re
import sys
import hashlib
import tomllib
from pathlib import Path

try:
    import pefile
except ImportError:
    sys.exit("pefile required:  python -m pip install pefile")

# Patch name -> export its pattern must land on, or None when the function is not
# exported (the patch is then only checked for a unique match). Every patch in
# patches.toml needs an entry, so a renamed patch cannot skip the check unnoticed.
EXPORTS = {
    "Affinity::CloudServices::Analytics::Emitter::DispatchSnowplowSelfDescribingEvent - Patch to ret":
        "?DispatchSnowplowSelfDescribingEvent@Emitter@Analytics@CloudServices"
        "@Affinity@@IEAAXW4AppIdentifier@34@",
    "snowplow::Emitter::start - Patch to ret": None,
    "Crashpad::CrashHandler::SetUploadsEnabled - Patch to always pass false":
        "?SetUploadsEnabled@CrashHandler@Crashpad@@QEAAX_N@Z",
}


def pat_to_regex(pat):
    out = b""
    for tok in pat.split():
        out += b"." if tok in ("?", "??") else re.escape(bytes([int(tok, 16)]))
    return re.compile(out, re.S)


def check(patch, path):
    name = patch["name"]
    data = path.read_bytes()
    print(f"\n{name}")
    print(f"file   : {path.name}  sha256 {hashlib.sha256(data).hexdigest()}")

    # pefile stops reading exports at 8192 names unless told otherwise
    pe = pefile.PE(data=data, fast_load=True, max_symbol_exports=0x100000)
    pe.parse_data_directories(
        [pefile.DIRECTORY_ENTRY["IMAGE_DIRECTORY_ENTRY_EXPORT"]])

    hits = [pe.get_rva_from_offset(m.start())
            for m in pat_to_regex(patch["pattern"]).finditer(data)]
    print(f"matches: {len(hits)} (need exactly 1)" +
          "".join(f"  RVA 0x{h:x}" for h in hits))
    if len(hits) != 1:
        print("FAIL: pattern is not unique -> the patcher would refuse it and "
              "terminate the process. Re-derive.")
        return False

    if name not in EXPORTS:
        print("FAIL: no entry for this patch in EXPORTS (was it renamed?).")
        return False
    export = EXPORTS[name]
    if export is None:
        print("PASS: signature is unique (function is not exported, entry not checked).")
        return True

    target = next((e.address for e in pe.DIRECTORY_ENTRY_EXPORT.symbols
                   if e.name and e.name.decode("utf8", "replace").startswith(export)),
                  None)
    if target is None:
        print(f"FAIL: {export} not found in exports.")
        print("      Serif may have renamed/inlined it - re-analyse.")
        return False
    if hits[0] != target:
        print(f"FAIL: pattern matches the wrong function (export is at RVA 0x{target:x}). Re-derive.")
        return False
    print("PASS: signature is unique and lands on the function entry.")
    return True


def main(app_dir):
    patches = tomllib.loads(
        (Path(__file__).parent / "patches.toml").read_text("utf8"))["patches"]
    ok = True
    for patch in patches:
        for module in patch["modules"]:
            path = Path(app_dir) / module
            if not path.is_file():
                print(f"\n{patch['name']}\nFAIL: {module} not found in {app_dir}.")
                ok = False
            elif not check(patch, path):
                ok = False
    print("\nAll signatures verified. Safe to ship." if ok
          else "\nAt least one signature failed.")
    return 0 if ok else 1


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1]))
