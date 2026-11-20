"""T2.13: compare pix-cli timing.checklist with PixStorage's own P3SGetRuleDefinitions / P3SRunRule called directly (ctypes,
independent of the managed Query wrapper pix-l2-host uses), on a run-local copy.

  python -I compare_checklist.py --pix-cli <pix-cli.exe> --capture <wpix> --copy <run-local copy.wpix>

Rule definitions (id, severity, title, description, category, doc keyword), result (1 NoData, 2 Passed, 3 Failed) and every
violation instance (type, id, details). Also checks that the copy is unchanged by the native calls. Exit code 1 on a difference.
"""
import argparse
import ctypes as C
import hashlib
import json
import os
import subprocess
import sys

sys.dont_write_bytecode = True
sys.stdout.reconfigure(encoding="utf-8")
PIX = os.environ.get("PIX_DIR", r"C:\Program Files\Microsoft PIX\2610.28")
RESULTS = {1: "NoData", 2: "Passed", 3: "Failed"}
SEVERITY = {1: "Critical", 2: "High", 3: "Medium", 4: "Low"}
INSTANCE = ["InvalidInstance", "WriteStatInstance", "PixCpuEventInstance", "PixGpuEventInstance", "FrameEventsInstance", "ThreadRuleInstance", "InformationInstance"]


class RuleDef(C.Structure):
    _fields_ = [("Id", C.c_uint32), ("Severity", C.c_int32), ("Title", C.c_wchar_p), ("Description", C.c_wchar_p), ("Category", C.c_wchar_p), ("DocKeyword", C.c_wchar_p)]


class Violation(C.Structure):
    _fields_ = [("Type", C.c_int32), ("Id", C.c_uint64), ("Details", C.c_wchar_p)]


def sha(p):
    with open(p, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()


def native(path):
    os.add_dll_directory(PIX)
    d = C.WinDLL(os.path.join(PIX, "PixStorage.dll"))
    defs = []
    DCB = C.CFUNCTYPE(None, C.c_void_p, C.POINTER(RuleDef))   # structs > 8 bytes arrive by reference on x64
    dcb = DCB(lambda _, r: defs.append({k: getattr(r.contents, k) for k, _ in RuleDef._fields_}))
    hr = d.P3SGetRuleDefinitions(C.c_wchar_p(path), dcb, None)
    if hr & 0x80000000:
        raise RuntimeError(f"P3SGetRuleDefinitions 0x{hr & 0xffffffff:08x}")
    out = {}
    for r in defs:
        vs = []
        VCB = C.CFUNCTYPE(None, C.c_void_p, C.POINTER(Violation))
        vcb = VCB(lambda _, v: vs.append((INSTANCE[v.contents.Type], v.contents.Id, v.contents.Details)))
        res = C.c_int32()
        hr = d.P3SRunRule(C.c_wchar_p(path), C.c_uint32(r["Id"]), C.byref(res), vcb, None)
        out[r["Id"]] = (SEVERITY.get(r["Severity"]), r["Title"], r["Description"], r["Category"], r["DocKeyword"],
                        None if hr & 0x80000000 else RESULTS.get(res.value), vs)
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--pix-cli", required=True)
    ap.add_argument("--capture", required=True)
    ap.add_argument("--copy", required=True)
    args = ap.parse_args()
    r = json.loads(subprocess.run([args.pix_cli, "timing.checklist", "--capture", args.capture], capture_output=True, text=True, encoding="utf-8").stdout)
    if not r["ok"]:
        raise SystemExit(json.dumps(r["error"]))
    ours = {x["id"]: (x["severity"], x["title"], x["description"], x["category"], x["docKeyword"], x.get("result"),
                      [(v["type"], v["id"], v["details"]) for v in x.get("violations") or []]) for x in r["data"]["rules"]}
    before = sha(args.copy)
    theirs = native(os.path.abspath(args.copy))
    diffs = 0
    for k in sorted(set(ours) | set(theirs)):
        same = ours.get(k) == theirs.get(k)
        diffs += not same
        print(("equal " if same else "DIFF  ") + f"rule {k}: {json.dumps(ours.get(k), ensure_ascii=False)}" + ("" if same else f"  PIX {json.dumps(theirs.get(k), ensure_ascii=False)}"))
    unchanged = sha(args.copy) == before
    diffs += not unchanged
    print(f"rules {len(ours)}, PIX {len(theirs)}, copy unchanged by P3SRunRule {unchanged}, different {diffs}")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
