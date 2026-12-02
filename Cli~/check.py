#!/usr/bin/env python3
"""
Offline compile check for the bridge's editor sources.

Compiles them with the Roslyn that ships inside the Unity install, against the same reference
assemblies Unity itself uses for an editor assembly. The point is a fast, safe feedback loop: a
syntax or type error is caught in a couple of seconds, instead of being discovered by the Editor,
which would drop it into Safe Mode and take the bridge offline with it.
"""

from __future__ import annotations

import json
import os
import re
import subprocess
import sys
from typing import Any, Dict, List, Optional, Tuple

WINDOWS_EDITOR_ROOTS = [
    r"C:\Program Files\Unity\Hub\Editor",
    r"C:\Program Files\Unity\Editor",
]
MAC_EDITOR_ROOTS = ["/Applications/Unity/Hub/Editor"]
LINUX_EDITOR_ROOTS = [os.path.expanduser("~/Unity/Hub/Editor")]


def project_unity_version(project: str) -> Optional[str]:
    path = os.path.join(project, "ProjectSettings", "ProjectVersion.txt")
    try:
        with open(path, "r", encoding="utf-8") as handle:
            for line in handle:
                if line.startswith("m_EditorVersion:"):
                    return line.split(":", 1)[1].strip()
    except OSError:
        return None
    return None


def find_editor_data(version: Optional[str], explicit: Optional[str]) -> Optional[str]:
    """Returns the Editor's Data directory, which is where the compiler and references live."""
    candidates: List[str] = []

    if explicit:
        candidates.extend([
            os.path.join(explicit, "Editor", "Data"),
            os.path.join(explicit, "Data"),
            explicit,
        ])

    roots = WINDOWS_EDITOR_ROOTS if os.name == "nt" else MAC_EDITOR_ROOTS + LINUX_EDITOR_ROOTS
    if version:
        for root in roots:
            candidates.append(os.path.join(root, version, "Editor", "Data"))
            candidates.append(os.path.join(root, version, "Unity.app", "Contents"))

    for candidate in candidates:
        if os.path.isdir(os.path.join(candidate, "Managed", "UnityEngine")):
            return candidate

    # Any installed version, newest first, as a fallback.
    for root in roots:
        if not os.path.isdir(root):
            continue
        for name in sorted(os.listdir(root), reverse=True):
            candidate = os.path.join(root, name, "Editor", "Data")
            if os.path.isdir(os.path.join(candidate, "Managed", "UnityEngine")):
                return candidate

    return None


def find_compiler(data: str) -> Tuple[Optional[str], Optional[str]]:
    """(executable, leading argument). Mirrors what the editor package does at runtime."""
    csc_dll = os.path.join(data, "DotNetSdkRoslyn", "csc.dll")
    dotnet = os.path.join(data, "NetCoreRuntime", "dotnet.exe" if os.name == "nt" else "dotnet")
    if os.path.isfile(csc_dll) and os.path.isfile(dotnet):
        return dotnet, csc_dll

    for relative in [
        os.path.join("Tools", "Roslyn", "csc.exe"),
        os.path.join("Tools", "Roslyn", "csc"),
        os.path.join("MonoBleedingEdge", "bin", "mcs.bat" if os.name == "nt" else "mcs"),
    ]:
        candidate = os.path.join(data, relative)
        if os.path.isfile(candidate):
            return candidate, None

    return None, None


def parse_version(version: Optional[str]) -> Optional[Tuple[int, int]]:
    match = re.match(r"^(\d+)\.(\d+)\.", version or "")
    return (int(match.group(1)), int(match.group(2))) if match else None


def version_from_install(data: str) -> Optional[str]:
    """The version folder a Hub install sits in, e.g. .../Hub/Editor/2020.3.49f1/Editor/Data."""
    for part in reversed(os.path.normpath(data).split(os.sep)):
        if parse_version(part + "."):
            return part
    return None


def language_version(version: Optional[str]) -> str:
    """The C# version Unity itself compiles with: 8 before 2021.2, 9 from then on."""
    parsed = parse_version(version)
    if parsed and parsed < (2021, 2):
        return "8.0"
    return "9.0"


def version_defines(version: Optional[str]) -> List[str]:
    """
    The UNITY_* version defines Unity would set. Without them, code guarded by a version check
    compiles differently here than it does in the Editor.
    """
    defines = ["UNITY_EDITOR", "UNITY_64"]
    if os.name == "nt":
        defines += ["UNITY_EDITOR_WIN", "UNITY_STANDALONE_WIN", "UNITY_STANDALONE"]
    elif sys.platform == "darwin":
        defines += ["UNITY_EDITOR_OSX", "UNITY_STANDALONE_OSX", "UNITY_STANDALONE"]
    else:
        defines += ["UNITY_EDITOR_LINUX", "UNITY_STANDALONE_LINUX", "UNITY_STANDALONE"]

    parsed = parse_version(version)
    if not parsed:
        return defines

    major, minor = parsed
    defines += ["UNITY_%d" % major, "UNITY_%d_%d" % (major, minor)]

    for year in range(2017, major + 1):
        last = minor if year == major else 4
        for step in range(1, last + 1):
            defines.append("UNITY_%d_%d_OR_NEWER" % (year, step))

    return sorted(set(defines))


def asmdef_references(sources_root: str) -> List[str]:
    """Assembly names an asmdef under the source root references, so the check mirrors the asmdef."""
    names: List[str] = []
    for current, _directories, files in os.walk(sources_root):
        for name in files:
            if not name.endswith(".asmdef"):
                continue
            try:
                with open(os.path.join(current, name), "r", encoding="utf-8") as handle:
                    definition = json.load(handle)
            except Exception:
                continue
            for reference in definition.get("references") or []:
                # GUID references cannot be resolved without the Editor; name references can.
                if not reference.startswith("GUID:"):
                    names.append(reference)
    return names


def reference_paths(project: str, data: str, sources_root: str) -> List[str]:
    references: List[str] = []

    # Both the framework assemblies and the Facades beside them, which is what Unity itself passes.
    # Facades holds this install's netstandard.dll, and Unity 6's modules are built against
    # netstandard 2.1, so their signatures name types only it forwards: without it the compiler
    # reports CS0012 for System.Object and friends on code that is perfectly fine. It has to be this
    # netstandard rather than the real ref assembly under Data/NetStandard, which collides with
    # mscorlib over which assembly defines the predefined types.
    framework = os.path.join(data, "UnityReferenceAssemblies", "unity-4.8-api")
    if not os.path.isdir(framework):
        # Unity 2020 and earlier: the Mono profile's reference assemblies.
        framework = os.path.join(data, "MonoBleedingEdge", "lib", "mono", "4.7.1-api")
    for directory in [framework, os.path.join(framework, "Facades")]:
        if os.path.isdir(directory):
            references += [
                os.path.join(directory, name) for name in os.listdir(directory) if name.endswith(".dll")
            ]

    # Only the module folder: Data/Managed/UnityEngine.dll is a separate legacy assembly whose types
    # collide with the modules', which is exactly the CS0433 storm Unity's own builds avoid.
    modules = os.path.join(data, "Managed", "UnityEngine")
    if os.path.isdir(modules):
        references += [os.path.join(modules, name) for name in os.listdir(modules) if name.endswith(".dll")]

    script_assemblies = os.path.join(project, "Library", "ScriptAssemblies")
    for name in asmdef_references(sources_root):
        candidate = os.path.join(script_assemblies, name + ".dll")
        if os.path.isfile(candidate):
            references.append(candidate)

    # Deduplicate by file name, keeping the first, so a package copy never shadows the Editor's.
    seen = set()
    unique = []
    for path in references:
        key = os.path.basename(path).lower()
        if key in seen:
            continue
        seen.add(key)
        unique.append(path)
    return unique


def source_files(sources_root: str) -> List[str]:
    files: List[str] = []
    for current, _directories, names in os.walk(sources_root):
        for name in names:
            if name.endswith(".cs"):
                files.append(os.path.join(current, name))
    return sorted(files)


def compile_check(project: str, sources_root: str, editor: Optional[str] = None) -> Dict[str, Any]:
    """
    Compiles against the project's Unity version, or against --editor when given, so one checkout
    can be checked against every version the package supports.
    """
    version = project_unity_version(project)
    data = find_editor_data(version, editor)
    if editor and data:
        version = version_from_install(data) or version
    if not data:
        return {
            "ok": False,
            "errors": [
                "No Unity install found for version %s. Pass --editor with the install path." % version
            ],
        }

    executable, leading = find_compiler(data)
    if not executable:
        return {"ok": False, "errors": ["No C# compiler found under %s." % data]}

    sources_root = os.path.abspath(sources_root)
    sources = source_files(sources_root)
    if not sources:
        return {"ok": False, "errors": ["No .cs files under %s." % sources_root]}

    references = reference_paths(project, data, sources_root)

    output_directory = os.path.join(project, "Library", "UnityBridge", "check")
    os.makedirs(output_directory, exist_ok=True)
    assembly = os.path.join(output_directory, "CompileCheck.dll")
    response_path = os.path.join(output_directory, "CompileCheck.rsp")

    lines = [
        "-target:library",
        "-nostdlib+",
        "-langversion:%s" % language_version(version),
        "-nowarn:0169,0414,0649,1701,1702",
        "-out:\"%s\"" % assembly,
    ]
    lines += ["-define:%s" % define for define in version_defines(version)]
    lines += ["-r:\"%s\"" % path for path in references]
    lines += ["\"%s\"" % path for path in sources]

    with open(response_path, "w", encoding="utf-8") as handle:
        handle.write("\n".join(lines))

    command = [executable]
    if leading:
        command.append(leading)
    command.append("@" + response_path)

    try:
        completed = subprocess.run(
            command,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            cwd=project,
            timeout=600,
        )
    except subprocess.TimeoutExpired:
        return {"ok": False, "errors": ["The compiler did not finish within 600s."]}

    output = completed.stdout.decode("utf-8", errors="replace")
    errors = [
        line.strip() for line in output.splitlines()
        if ": error " in line or line.strip().startswith("error ")
    ]
    warnings = [line.strip() for line in output.splitlines() if ": warning " in line and "CS2023" not in line]

    return {
        "ok": completed.returncode == 0 and not errors,
        "exitCode": completed.returncode,
        "compiler": executable if not leading else "%s %s" % (executable, os.path.basename(leading)),
        "unityVersion": version,
        "langVersion": language_version(version),
        "editorData": data,
        "sourceCount": len(sources),
        "referenceCount": len(references),
        "errors": errors,
        "warnings": warnings,
        "responseFile": response_path,
    }


if __name__ == "__main__":
    root = sys.argv[1] if len(sys.argv) > 1 else os.getcwd()
    here = os.path.dirname(os.path.abspath(__file__))
    print(json.dumps(compile_check(root, os.path.abspath(os.path.join(here, "..", "Editor"))), indent=2))
