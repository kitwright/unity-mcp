#!/usr/bin/env python3
"""Times the patch server from "file saved" to "patch ready", outside Unity.

Builds a throwaway project whose Assembly-CSharp is this package's own Editor code, starts Server~/bin on the Editor's
dotnet and edits one method body over and over. The first edit of a server is reported apart: it pays for the baseline
module, Cecil's resolver and the JIT.

    python hotreload.py --unity "C:/Program Files/Unity/Hub/Editor/6000.3.23f1/Editor/Data" \\
        --reference <project>/Library/PackageCache/com.unity.nuget.newtonsoft-json@*/Runtime/Newtonsoft.Json.dll \\
        --reference <project>/Library/ScriptAssemblies/UnityEngine.UI.dll
"""
import argparse
import json
import os
import shutil
import statistics
import subprocess
import tempfile
import time
from pathlib import Path

PACKAGE = Path(__file__).resolve().parents[2]


def make_project(root, unity, extra_references, edited):
    assets = root / "Assets" / "Editor"
    shutil.copytree(PACKAGE / "Editor", assets, ignore=shutil.ignore_patterns("*.meta", "*.asmdef", "*.dll"))
    # Folders with an asmdef of their own are optional integrations of packages this project does not have.
    for asmdef in (PACKAGE / "Editor").rglob("*.asmdef"):
        folder = asmdef.parent.relative_to(PACKAGE / "Editor")
        if folder.parts and folder.parts[0] != "HotReload":
            shutil.rmtree(assets / folder, ignore_errors=True)
    references = sorted((unity / "Managed" / "UnityEngine").glob("*.dll"))
    references.append(unity / "NetStandard" / "ref" / "2.1.0" / "netstandard.dll")
    references += sorted((unity / "NetStandard" / "compat" / "2.1.0" / "shims" / "netfx").glob("*.dll"))
    references.append(PACKAGE / "Editor" / "HotReload" / "Plugins" / "KitWright.Harmony.dll")
    references += extra_references
    sources = sorted(assets.rglob("*.cs"))
    lines = ["-target:library", '-out:"Library/Bee/artifacts/900bE.dag/Assembly-CSharp.dll"', "-langversion:9.0", "-unsafe", "-debug:portable",
             "-define:UNITY_EDITOR;UNITY_2022_3_OR_NEWER;UNITY_6000_0_OR_NEWER;UNITY_6000_3_OR_NEWER;UNITY_EDITOR_WIN"]
    lines += [f'-r:"{r.as_posix()}"' for r in references]
    generator = next((unity / "Tools").rglob("Unity.SourceGenerators.dll"), None)
    if generator:
        lines.append(f'-analyzer:"{generator.as_posix()}"')
    lines += [f'"{s.relative_to(root).as_posix()}"' for s in sources]
    rsp = root / "Library" / "Bee" / "artifacts" / "900bE.dag" / "Assembly-CSharp.rsp"
    rsp.parent.mkdir(parents=True)
    rsp.write_text("\n".join(lines), encoding="utf-8")

    target = assets / edited
    text = target.read_text(encoding="utf-8-sig")
    brace = text.index("{", text.index("class " + target.stem.split(".")[0]))
    target.write_text(text[:brace + 1] + "\n        private static int KwBenchProbe() => 1000000;\n" + text[brace + 1:], encoding="utf-8")
    return target


def wait_for(probe, what, server, timeout=180):
    end = time.perf_counter() + timeout
    while time.perf_counter() < end:
        value = probe()
        if value is not None:
            return value
        if server.poll() is not None:
            raise SystemExit(f"server exited {server.returncode} while waiting for {what}")
        time.sleep(0.002)
    raise SystemExit("timed out waiting for " + what)


def status_is_ready(out):
    try:
        status = json.loads((out / "server.json").read_text())
        if status["state"] != "ready":
            return None
        if "Assembly-CSharp" not in status["assemblies"]:
            raise SystemExit("no baseline: " + (out / "server.log").read_text(encoding="utf-8"))
        return True
    except (OSError, ValueError, KeyError):
        return None


def outcome_after(out, seen):
    for path in out.glob("outcome-*.json"):
        if path.name not in seen:
            try:
                return path.name, json.loads(path.read_text())
            except (OSError, ValueError):
                return None
    return None


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--unity", required=True, type=Path, help="the Editor's Data folder")
    parser.add_argument("--reference", action="append", default=[], type=Path,
                        help="a dll the sources need: Newtonsoft.Json.dll, UnityEngine.UI.dll, ... from a project's Library")
    parser.add_argument("--server", type=Path, default=PACKAGE / "Server~" / "bin" / "KitWright.PatchServer.dll")
    parser.add_argument("--file", default="HotReload/HotReloadEngine.cs", help="the edited file, relative to Editor/")
    parser.add_argument("--launches", type=int, default=5)
    parser.add_argument("--warm", type=int, default=8, help="warm edits per launch")
    parser.add_argument("--settle", type=float, default=5, help="seconds between ready and the first edit")
    parser.add_argument("--verify", action="store_true", help="leave the background check of slim patches on")
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()

    dotnet = args.unity / "NetCoreRuntime" / ("dotnet.exe" if os.name == "nt" else "dotnet")
    environment = dict(os.environ, KW_NO_VERIFY="" if args.verify else "1")
    baselines, cold, warm = [], [], []
    for launch in range(args.launches):
        root = Path(tempfile.mkdtemp(prefix="kw-hotreload-bench-"))
        target = make_project(root, args.unity, args.reference, args.file)
        out = root / "Library" / "KitWright" / "HotReload"
        original = target.read_text(encoding="utf-8")
        started = time.perf_counter()
        server = subprocess.Popen([str(dotnet), str(args.server), "serve", str(root)], env=environment)
        try:
            wait_for(lambda: status_is_ready(out), "ready", server)
            baselines.append((time.perf_counter() - started) * 1000)
            seen = set()
            time.sleep(args.settle)
            for edit in range(1 + args.warm):
                time.sleep(3 if args.verify else 0.5)
                text = original.replace("1000000", str(1000001 + edit))
                saved = time.perf_counter()
                target.write_text(text, encoding="utf-8")
                name, outcome = wait_for(lambda: outcome_after(out, seen), "an outcome", server)
                total = (time.perf_counter() - saved) * 1000
                seen.add(name)
                if outcome["verdict"] != "applied":
                    raise SystemExit(f"unexpected outcome: {outcome}")
                (warm if edit else cold).append((total, outcome["compile_ms"]))
        finally:
            server.kill()
            server.wait()
            if args.keep:
                print("kept", root)
            else:
                shutil.rmtree(root, ignore_errors=True)

    median = statistics.median
    print(f"baseline (start to ready)     {median(baselines):8.0f} ms")
    for label, runs in (("cold first patch", cold), ("warm patch", warm)):
        total = median(t for t, _ in runs)
        build = median(b for _, b in runs)
        print(f"{label:29s} {total:8.0f} ms  build {build:.0f} ms, watch+debounce+write {median(t - b for t, b in runs):.0f} ms  (n={len(runs)})")


if __name__ == "__main__":
    main()
