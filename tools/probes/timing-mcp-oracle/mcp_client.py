"""Minimal stdio JSON-RPC client for PIX's PixTimingCapturesMcp.exe (shipped with PIX 2610.28).

Oracle only: pix-cli never calls the MCP server. The server opens the capture itself, so always
hand it a run-local copy (its migrate/bookmark tools write to captures; queries do not).
"""
import json
import subprocess

DEFAULT_EXE = r"C:\Program Files\Microsoft PIX\2610.28\PixTimingCapturesMcp.exe"


class McpOracle:
    def __init__(self, capture, exe=DEFAULT_EXE):
        self.p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
        self.nid = 0
        self._call("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                  "clientInfo": {"name": "pix-cli-oracle", "version": "0"}})
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})
        opened = self.tool("tc_open_capture", {"filePath": capture})
        if not (isinstance(opened, dict) and opened.get("opened")):
            raise RuntimeError(f"open failed: {opened}")
        self.tool("tc_set_response_options", {"destination": "inline"})
        for cat in ["cpu", "io", "memory", "metrics", "gpu"]:
            self.tool("tc_set_category_enabled", {"category": cat, "enabled": True})

    def _send(self, msg):
        self.p.stdin.write(json.dumps(msg) + "\n")
        self.p.stdin.flush()

    def _call(self, method, params):
        self.nid += 1
        self._send({"jsonrpc": "2.0", "id": self.nid, "method": method, "params": params})
        while True:
            line = self.p.stdout.readline()
            if not line:
                raise RuntimeError("MCP server closed")
            r = json.loads(line)
            if r.get("id") == self.nid:
                return r

    def tool(self, name, args):
        r = self._call("tools/call", {"name": name, "arguments": args})
        if "error" in r:
            raise RuntimeError(f"{name}: {r['error']}")
        txt = "".join(c.get("text", "") for c in r["result"].get("content", []))
        try:
            return json.loads(txt)
        except ValueError:
            return txt

    def close(self):
        self.p.stdin.close()
        self.p.wait(timeout=30)
