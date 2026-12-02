#!/usr/bin/env python3
"""
ub - the Unity Bridge client.

Drives a running Unity Editor from the command line, for Unity versions that have no
first-party CLI. Talks newline-delimited JSON over a loopback TCP socket to the
com.nptp.unity-bridge editor package.

    ub status
    ub commands scene
    ub eval 'return Selection.activeGameObject?.name;' --expr
    ub run gameobject.create name=Probe parent=Root
    ub logs --level error --after 0
    ub recompile
    ub mcp                       # serve the same surface over MCP, for clients with no shell

Zero dependencies: standard library only, Python 3.8+.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import socket
import sys
import time
import uuid
from typing import Any, Dict, Iterable, List, Optional

# The CLI runs from inside the package, which for a git or registry install is Unity's package
# cache. Bytecode written there would leave stray files in a folder Unity treats as its own.
sys.dont_write_bytecode = True

PACKAGE_NAME = "com.nptp.unity-bridge"

VERSION = "0.1.0"
INSTANCE_RELATIVE = os.path.join("Library", "UnityBridge", "instance.json")
LOCKFILE_RELATIVE = os.path.join("Temp", "UnityLockfile")

EXIT_OK = 0
EXIT_ERROR = 1
EXIT_USAGE = 2
EXIT_NO_EDITOR = 3
EXIT_EDITOR_BUSY = 4
EXIT_COMMAND_FAILED = 5
EXIT_TIMEOUT = 6


# --------------------------------------------------------------------------- errors


class BridgeError(Exception):
    """Anything that stops a command, with an exit code the shell can branch on."""

    def __init__(self, message: str, code: int = EXIT_ERROR, detail: Any = None):
        super().__init__(message)
        self.message = message
        self.code = code
        self.detail = detail


class EditorUnreachable(BridgeError):
    def __init__(self, message: str, detail: Any = None):
        super().__init__(message, EXIT_NO_EDITOR, detail)


class EditorBusy(BridgeError):
    def __init__(self, message: str, detail: Any = None):
        super().__init__(message, EXIT_EDITOR_BUSY, detail)


# --------------------------------------------------------------- sibling modules


def sibling(name: str):
    """
    Load one of this folder's other modules by path.

    A bare ``import wake`` relies on the script's own directory being on ``sys.path``, which
    isolated mode (``python -I``) removes. ``mcp`` is worse: there is a real package by that
    name on PyPI, so a bare import can reach an unrelated installed module instead of the file
    next to this one. Both cases are an explicit path away.
    """
    import importlib.util

    filename = os.path.join(os.path.dirname(os.path.abspath(__file__)), name + ".py")
    spec = importlib.util.spec_from_file_location("ub_" + name, filename)
    if spec is None or spec.loader is None:
        raise BridgeError("cannot load %s" % filename)

    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


# ---------------------------------------------------------------------- discovery


def find_project_root(start: Optional[str] = None) -> Optional[str]:
    """Walks up from a directory looking for a Unity project."""
    current = os.path.abspath(start or os.getcwd())
    while True:
        if os.path.isfile(os.path.join(current, "ProjectSettings", "ProjectVersion.txt")):
            return current
        parent = os.path.dirname(current)
        if parent == current:
            return None
        current = parent


def resolve_project(explicit: Optional[str]) -> str:
    if explicit:
        root = os.path.abspath(explicit)
        if not os.path.isfile(os.path.join(root, "ProjectSettings", "ProjectVersion.txt")):
            raise BridgeError(
                "'%s' is not a Unity project: no ProjectSettings/ProjectVersion.txt." % root, EXIT_USAGE
            )
        return root

    from_env = os.environ.get("UNITY_BRIDGE_PROJECT") or os.environ.get("UNITY_PROJECT_PATH")
    if from_env:
        return resolve_project(from_env)

    # The CLI lives inside the package, so its own location finds the project it ships with.
    root = find_project_root() or find_project_root(os.path.dirname(os.path.abspath(__file__)))
    if not root:
        raise BridgeError(
            "No Unity project found here or above. Pass --project, or set UNITY_BRIDGE_PROJECT.", EXIT_USAGE
        )
    return root


def process_alive(pid: int) -> Optional[bool]:
    """True, False, or None when it cannot be determined."""
    if pid <= 0:
        return False
    if os.name == "nt":
        try:
            import ctypes

            kernel32 = ctypes.windll.kernel32
            handle = kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
            if not handle:
                return False
            try:
                code = ctypes.c_ulong()
                if kernel32.GetExitCodeProcess(handle, ctypes.byref(code)):
                    return code.value == 259  # STILL_ACTIVE
                return True
            finally:
                kernel32.CloseHandle(handle)
        except Exception:
            return None
    try:
        os.kill(pid, 0)
        return True
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    except Exception:
        return None


# ------------------------------------------------------------------------ transport


class Bridge:
    """One client session against one Editor. Each call uses a fresh short-lived connection."""

    def __init__(self, project: Optional[str] = None, port: Optional[int] = None, quiet: bool = True):
        self.project = resolve_project(project)
        self.port_override = port
        self.quiet = quiet
        self._instance: Optional[Dict[str, Any]] = None

    # -- instance file

    @property
    def instance_path(self) -> str:
        return os.path.join(self.project, INSTANCE_RELATIVE)

    def read_instance(self, refresh: bool = False) -> Dict[str, Any]:
        if self._instance is not None and not refresh:
            return self._instance

        path = self.instance_path
        if not os.path.isfile(path):
            raise EditorUnreachable(
                "No bridge instance file at %s.\n"
                "Either no Editor is open on this project, or the com.nptp.unity-bridge package has not "
                "loaded yet. Open the project in Unity, give it focus so it imports, then retry." % path
            )

        try:
            with open(path, "r", encoding="utf-8") as handle:
                self._instance = json.load(handle)
        except Exception as error:
            raise EditorUnreachable("Could not read %s: %s" % (path, error))

        return self._instance

    def editor_state_hint(self) -> str:
        """Why a connection might have failed, read from outside the Editor."""
        try:
            instance = self.read_instance(refresh=True)
        except BridgeError:
            return "no instance file"

        pid = int(instance.get("pid", 0) or 0)
        alive = process_alive(pid)
        locked = os.path.isfile(os.path.join(self.project, LOCKFILE_RELATIVE))

        if alive is False:
            return "editor process %d is gone (stale instance file)" % pid
        if alive is None:
            return "editor process %d state unknown" % pid
        if locked:
            return "editor %d is running but not answering: compiling, importing, or reloading" % pid
        return "editor %d is running but not answering" % pid

    # -- single request

    def request(
        self,
        command: str,
        args: Optional[Dict[str, Any]] = None,
        timeout: float = 60.0,
        retry_seconds: float = 0.0,
        connect_timeout: float = 5.0,
    ) -> Dict[str, Any]:
        """
        Sends one command and returns its result payload.

        retry_seconds keeps retrying while the Editor is unreachable, which is how a caller rides
        out a domain reload: the server dies with the old domain and comes back with the new one.
        """
        deadline = time.monotonic() + max(0.0, retry_seconds)
        attempt = 0

        while True:
            attempt += 1
            try:
                return self._request_once(command, args or {}, timeout, connect_timeout)
            except (EditorUnreachable, EditorBusy) as error:
                if time.monotonic() >= deadline:
                    raise
                self._note("waiting for the Editor (%s), retrying..." % error.message.split("\n")[0])
                self._instance = None
                time.sleep(min(1.0, 0.2 * attempt))

    def _request_once(
        self, command: str, args: Dict[str, Any], timeout: float, connect_timeout: float
    ) -> Dict[str, Any]:
        instance = self.read_instance()
        port = self.port_override or int(instance.get("port", 0) or 0)
        token = instance.get("token")
        if not port:
            raise EditorUnreachable("The instance file names no port: %s" % self.instance_path)

        payload = {
            "id": uuid.uuid4().hex[:12],
            "command": command,
            "args": args,
        }
        if token:
            payload["token"] = token
        # Give the Editor a little less than the socket, so a server-side timeout wins the race
        # and reports something useful instead of the socket just dying.
        payload["timeoutMs"] = int(max(1.0, timeout - 1.0) * 1000)

        connection = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        connection.settimeout(connect_timeout)
        try:
            try:
                connection.connect(("127.0.0.1", port))
            except (ConnectionRefusedError, socket.timeout, OSError) as error:
                raise EditorBusy(
                    "Nothing is listening on 127.0.0.1:%d (%s).\nLikely cause: %s."
                    % (port, type(error).__name__, self.editor_state_hint())
                )

            connection.settimeout(timeout)
            connection.sendall((json.dumps(payload, ensure_ascii=False) + "\n").encode("utf-8"))

            line = self._read_line(connection, timeout)
        finally:
            try:
                connection.close()
            except Exception:
                pass

        if line is None:
            raise EditorBusy(
                "The Editor closed the connection without answering '%s'.\n"
                "That normally means a domain reload started mid-command. Retry." % command
            )

        try:
            response = json.loads(line)
        except Exception as error:
            raise BridgeError("The Editor sent a malformed response: %s" % error, EXIT_ERROR, line[:2000])

        if response.get("ok"):
            # The Editor flags things it noticed but did not fail over, such as an argument the
            # command does not take. Silence there is how a typo becomes a plausible wrong answer.
            for warning in response.get("warnings") or []:
                print("warning: %s" % warning, file=sys.stderr)
            return response

        error_object = response.get("error") or {}
        kind = error_object.get("kind", "commandFailed")
        message = error_object.get("message", "The command failed.")
        detail = error_object.get("details")

        if kind == "editorBusy":
            raise EditorBusy(message, detail)
        if kind == "timeout":
            raise BridgeError(message, EXIT_TIMEOUT, detail)
        if kind == "unknownCommand":
            suggestions = error_object.get("suggestions") or []
            if suggestions:
                message += "\nDid you mean: " + ", ".join(suggestions)
            raise BridgeError(message, EXIT_USAGE, detail)
        if kind == "unauthorised":
            raise BridgeError(message + "\nRe-read the instance file; the token changes per session.", EXIT_ERROR)
        raise BridgeError(message, EXIT_COMMAND_FAILED, detail)

    @staticmethod
    def _read_line(connection: socket.socket, timeout: float) -> Optional[str]:
        chunks: List[bytes] = []
        deadline = time.monotonic() + timeout
        while True:
            if time.monotonic() > deadline:
                raise BridgeError("Timed out reading the Editor's response.", EXIT_TIMEOUT)
            try:
                chunk = connection.recv(65536)
            except socket.timeout:
                raise BridgeError("Timed out reading the Editor's response.", EXIT_TIMEOUT)
            if not chunk:
                break
            chunks.append(chunk)
            if b"\n" in chunk:
                break

        data = b"".join(chunks)
        if not data:
            return None
        return data.split(b"\n", 1)[0].decode("utf-8", errors="replace")

    def result(self, command: str, args: Optional[Dict[str, Any]] = None, **kwargs) -> Any:
        return self.request(command, args, **kwargs).get("result")

    def _note(self, message: str) -> None:
        if not self.quiet:
            print("ub: %s" % message, file=sys.stderr)

    # -- composite helpers

    #: States the Editor passes through rather than rests in. Waiting always waits these out.
    TRANSITIONAL_STATES = frozenset({"compiling", "importing", "enteringPlayMode"})

    def wait_until_settled(
        self,
        accept: Optional[Iterable[str]] = None,
        timeout: float = 300.0,
        settle: float = 0.6,
        poll: float = 0.4,
    ) -> Dict[str, Any]:
        """
        Waits for the Editor to stop moving, and optionally to land in a particular state.

        A domain reload makes the server vanish and come back, so unreachable counts as "still
        busy" until the deadline rather than as a failure. The state has to hold across two
        consecutive polls, because Unity reports a brief settled window between finishing a
        compile and starting the reload that follows it.

        `accept` is the set of states to wait for, for example {"playing"} after entering Play
        mode. Without it, any non-transitional state will do, which is what you want when the
        destination depends on what the Editor was doing.
        """
        wanted = frozenset(accept) if accept else None
        deadline = time.monotonic() + timeout
        settled_since: Optional[float] = None
        last_state = "unknown"

        while time.monotonic() < deadline:
            try:
                status = self.result("editor.status", timeout=20.0)
                last_state = status.get("state", "unknown")

                acceptable = last_state not in self.TRANSITIONAL_STATES and (
                    wanted is None or last_state in wanted
                )

                if acceptable:
                    if settled_since is None:
                        settled_since = time.monotonic()
                    elif time.monotonic() - settled_since >= settle:
                        return status
                else:
                    settled_since = None
            except (EditorUnreachable, EditorBusy) as error:
                settled_since = None
                last_state = "unreachable"
                self._note(str(error).splitlines()[0])
            except BridgeError as error:
                settled_since = None
                last_state = "error: %s" % error.message.splitlines()[0]

            time.sleep(poll)

        raise BridgeError(
            "The Editor did not reach %s within %gs (last state: %s)."
            % ("/".join(sorted(wanted)) if wanted else "a settled state", timeout, last_state),
            EXIT_TIMEOUT,
        )

    def wait_until_ready(self, timeout: float = 300.0, settle: float = 0.6,
                         poll: float = 0.4) -> Dict[str, Any]:
        return self.wait_until_settled({"ready"}, timeout, settle, poll)

    def console_since(
        self, after_sequence: int, levels: Optional[Iterable[str]] = None, limit: int = 500
    ) -> Dict[str, Any]:
        args: Dict[str, Any] = {"afterSeq": after_sequence, "limit": limit}
        if levels:
            args["levels"] = list(levels)
        return self.result("console.read", args, timeout=30.0, retry_seconds=20.0)


# ------------------------------------------------------------------------ printing


def emit(value: Any, as_json: bool) -> None:
    if as_json:
        print(json.dumps(value, indent=2, ensure_ascii=False))
    else:
        print(human(value))


def human(value: Any, indent: int = 0) -> str:
    pad = "  " * indent
    if isinstance(value, dict):
        lines = []
        for key, item in value.items():
            if isinstance(item, (dict, list)) and item:
                lines.append("%s%s:" % (pad, key))
                lines.append(human(item, indent + 1))
            else:
                lines.append("%s%s: %s" % (pad, key, compact(item)))
        return "\n".join(lines)
    if isinstance(value, list):
        if not value:
            return "%s(none)" % pad
        lines = []
        for item in value:
            if isinstance(item, (dict, list)):
                lines.append("%s-" % pad)
                lines.append(human(item, indent + 1))
            else:
                lines.append("%s- %s" % (pad, compact(item)))
        return "\n".join(lines)
    return "%s%s" % (pad, compact(value))


def compact(value: Any) -> str:
    if value is None:
        return "-"
    if isinstance(value, bool):
        return "yes" if value else "no"
    if isinstance(value, (dict, list)):
        return json.dumps(value, ensure_ascii=False)
    return str(value)


INSTANCE_ID_RE = re.compile(r"^@-?\d+$")


def parse_pairs(pairs: Iterable[str]) -> Dict[str, Any]:
    """
    Turns key=value arguments into typed json.

    Values are read as json first, so numbers, booleans, arrays and objects work as written, and
    anything that is not valid json stays a string. Prefix with @ to read a file.

    @ is overloaded: the bridge's own selectors use @<instanceId> to address an object, and every
    command that reports an object hands one back. A value of @ followed by an integer is therefore
    that selector, not a filename, and is passed through untouched.
    """
    args: Dict[str, Any] = {}
    for pair in pairs:
        if "=" not in pair:
            raise BridgeError("Argument '%s' is not key=value." % pair, EXIT_USAGE)
        key, raw = pair.split("=", 1)
        key = key.strip()

        if raw.startswith("@") and len(raw) > 1 and not INSTANCE_ID_RE.match(raw):
            path = raw[1:]
            try:
                with open(path, "r", encoding="utf-8") as handle:
                    args[key] = handle.read()
            except OSError as error:
                raise BridgeError(
                    "Cannot read '%s' for %s: %s.\n"
                    "A value starting with @ is read from a file; @<number> is an instance id."
                    % (path, key, error.strerror or error), EXIT_USAGE
                )
            continue

        try:
            args[key] = json.loads(raw)
        except Exception:
            args[key] = raw
    return args


def format_log_entry(entry: Dict[str, Any], show_stack: bool = False) -> str:
    level = (entry.get("level") or "log").upper()
    marker = {
        "ERROR": "E",
        "EXCEPTION": "X",
        "ASSERT": "A",
        "WARNING": "W",
        "LOG": " ",
    }.get(level, " ")
    message = (entry.get("message") or "").rstrip()
    text = "%s %5s  %s" % (marker, entry.get("seq", "?"), message)
    if show_stack and entry.get("stack"):
        text += "\n" + "\n".join("        " + line for line in entry["stack"].rstrip().splitlines())
    return text


# ----------------------------------------------------------------------- commands


def cmd_status(bridge: Bridge, options) -> int:
    try:
        status = bridge.result("editor.status", timeout=options.timeout, retry_seconds=options.wait)
    except (EditorUnreachable, EditorBusy) as error:
        if options.json:
            emit({"reachable": False, "reason": str(error), "project": bridge.project}, True)
        else:
            print("Editor: unreachable\n%s" % error)
        return error.code

    if options.json:
        emit(status, True)
        return EXIT_OK

    scenes = status.get("scenes") or []
    print("Project      %s" % status.get("projectName"))
    print("Path         %s" % status.get("projectPath"))
    print("Unity        %s" % status.get("unityVersion"))
    print("Bridge       %s  (port %s, pid %s)" % (
        status.get("bridgeVersion"),
        (status.get("server") or {}).get("port"),
        (status.get("server") or {}).get("pid"),
    ))
    print("State        %s" % status.get("state"))
    print("Play mode    playing=%s paused=%s" % (status.get("isPlaying"), status.get("isPaused")))
    print("Focused      %s" % status.get("isApplicationActive"))
    print("Build target %s" % status.get("activeBuildTarget"))
    print("Scenes       %s" % (", ".join(
        "%s%s" % (scene.get("name"), "*" if scene.get("isDirty") else "") for scene in scenes
    ) or "(none)"))
    selection = status.get("selection") or []
    print("Selection    %s" % (", ".join(item.get("name", "?") for item in selection) or "(none)"))
    print("Console seq  %s" % status.get("consoleSequence"))
    return EXIT_OK


def cmd_ping(bridge: Bridge, options) -> int:
    started = time.monotonic()
    result = bridge.result("bridge.ping", timeout=options.timeout, retry_seconds=options.wait)
    elapsed = (time.monotonic() - started) * 1000
    if options.json:
        emit(result, True)
    else:
        print("pong from %s (%s, pid %s) in %.0fms" % (
            result.get("projectName"), result.get("unityVersion"), result.get("pid"), elapsed
        ))
        print("domain %s, ticks %s" % (
            result.get("domainId"), (result.get("server") or {}).get("dispatcherTicks")
        ))
    return EXIT_OK


def cmd_commands(bridge: Bridge, options) -> int:
    args: Dict[str, Any] = {}
    if options.filter:
        args["filter"] = options.filter
    if options.group:
        args["group"] = options.group

    result = bridge.result("bridge.commands", args, timeout=options.timeout, retry_seconds=options.wait)
    if options.json:
        emit(result, True)
        return EXIT_OK

    commands = result.get("commands") or []
    width = max((len(entry["name"]) for entry in commands), default=10)
    for entry in commands:
        flag = "!" if entry.get("mutating") else " "
        print("%s %-*s  %s" % (flag, width, entry["name"], entry.get("summary", "")))
        if options.verbose:
            for arg in entry.get("args") or []:
                required = "required" if arg.get("required") else "optional"
                print("    %-16s %-8s %-8s %s" % (
                    arg["name"], arg.get("type", "string"), required, arg.get("summary", "")
                ))
    print("\n%d commands in groups: %s" % (result.get("count", 0), ", ".join(result.get("groups") or [])))
    return EXIT_OK


def cmd_run(bridge: Bridge, options) -> int:
    args = parse_pairs(options.args)
    if options.json_args:
        extra = json.loads(options.json_args)
        if not isinstance(extra, dict):
            raise BridgeError("--json-args must be a json object.", EXIT_USAGE)
        args.update(extra)

    result = bridge.result(options.command, args, timeout=options.timeout, retry_seconds=options.wait)
    emit(result, options.json)
    return EXIT_OK


def cmd_eval(bridge: Bridge, options) -> int:
    if options.file:
        with open(options.file, "r", encoding="utf-8") as handle:
            code = handle.read()
    elif options.code:
        code = options.code
    else:
        code = sys.stdin.read()

    if not code.strip():
        raise BridgeError("Nothing to evaluate. Pass code, --file, or pipe it on stdin.", EXIT_USAGE)

    args: Dict[str, Any] = {
        "code": code,
        "expression": bool(options.expr),
        "maxDepth": options.depth,
        "runTimeoutMs": int(options.timeout * 1000),
        "compileTimeoutMs": int(options.timeout * 1000),
    }
    if options.using:
        args["usings"] = options.using

    try:
        result = bridge.result(options.command_name, args, timeout=options.timeout + 20, retry_seconds=options.wait)
    except BridgeError as error:
        if options.json:
            emit({"ok": False, "error": error.message, "detail": error.detail}, True)
            return error.code
        print(error.message, file=sys.stderr)
        detail = error.detail or {}
        for item in (detail.get("errors") or []):
            print("  %s" % item, file=sys.stderr)
        if detail.get("stack"):
            print(detail["stack"], file=sys.stderr)
        return error.code

    if options.json:
        emit(result, True)
        return EXIT_OK

    for entry in result.get("logs") or []:
        print(format_log_entry(entry))
    if result.get("returned"):
        emit(result.get("value"), True)
    else:
        print("(no value returned in %sms%s)" % (
            result.get("runMs"), ", cached build" if result.get("fromCache") else ""
        ))
    for warning in result.get("warnings") or []:
        print("warning: %s" % warning, file=sys.stderr)
    return EXIT_OK


def cmd_logs(bridge: Bridge, options) -> int:
    levels = None
    if options.level:
        levels = []
        for level in options.level:
            levels.extend(part.strip().lower() for part in level.split(","))
    if options.errors:
        levels = ["error", "exception", "assert"]

    after = options.after
    if after < 0:
        status = bridge.result("console.read", {"afterSeq": 0, "limit": 1}, timeout=options.timeout)
        after = max(0, int(status.get("sequence", 0)) - 0)

    while True:
        result = bridge.console_since(after, levels, options.limit)
        entries = result.get("entries") or []
        if options.json:
            emit(result, True)
        else:
            for entry in entries:
                print(format_log_entry(entry, options.stacks))
        after = int(result.get("sequence", after))
        if not options.follow:
            break
        time.sleep(options.interval)

    return EXIT_OK


def cmd_wait(bridge: Bridge, options) -> int:
    status = bridge.wait_until_settled(options.state, timeout=options.timeout)
    if options.json:
        emit(status, True)
    else:
        print("%s (%d scenes open)" % (status.get("state"), len(status.get("scenes") or [])))
    return EXIT_OK


def cmd_recompile(bridge: Bridge, options) -> int:
    """
    Pick up edited scripts, ride out the domain reload, then report what the compiler said.

    A refresh is what picks up edited files, and it compiles what changed on its way through, so
    that is the default. --force additionally asks for a full recompile, which is only worth it when
    something is stale in a way a refresh does not catch. The two are never issued together: a
    refresh starts a build that a compilation request in the same frame would interrupt.
    """
    refuse_if_playing(bridge, options, "recompile")
    before = int(bridge.result("console.read", {"afterSeq": 0, "limit": 1}, timeout=30.0).get("sequence", 0))

    bridge.result("editor.refresh", {"synchronous": True}, timeout=options.timeout,
                  retry_seconds=max(options.wait, 15.0))
    status = bridge.wait_until_settled(timeout=options.timeout)

    if options.force:
        bridge.result("editor.recompile", timeout=60.0, retry_seconds=15.0)
        status = bridge.wait_until_settled(timeout=options.timeout)

    result = bridge.console_since(before, ["error", "exception", "assert"] if options.errors_only else None, 500)
    entries = result.get("entries") or []
    errors = [entry for entry in entries if (entry.get("level") in ("error", "exception", "assert"))]

    if options.json:
        emit({"state": status.get("state"), "errors": errors, "entries": entries}, True)
        return EXIT_COMMAND_FAILED if errors else EXIT_OK

    for entry in entries:
        print(format_log_entry(entry, options.stacks))
    if errors:
        print("\n%d compile or console error(s) after recompile." % len(errors))
        return EXIT_COMMAND_FAILED
    print("recompiled cleanly; Editor is %s." % status.get("state"))
    return EXIT_OK


def refuse_if_playing(bridge: Bridge, options, action: str) -> None:
    """
    Unity defers asset import and script compilation while the Editor is in Play mode, so asking
    for either there does nothing visible and then appears to hang. Saying so beats waiting.
    """
    if getattr(options, "while_playing", False):
        return

    status = bridge.result("editor.status", timeout=30.0, retry_seconds=options.wait)
    if not status.get("isPlaying"):
        return

    raise BridgeError(
        "The Editor is in Play mode, where Unity defers asset import and script compilation, so a "
        "%s would do nothing and then look like a hang.\n"
        "Leave Play mode first with 'ub play stop', or pass --while-playing to try anyway." % action,
        EXIT_EDITOR_BUSY,
    )


def cmd_refresh(bridge: Bridge, options) -> int:
    refuse_if_playing(bridge, options, "refresh")
    bridge.result("editor.refresh", {"synchronous": not options.asynchronous},
                  timeout=options.timeout, retry_seconds=options.wait)
    status = bridge.wait_until_settled(timeout=options.timeout)
    if options.json:
        emit(status, True)
    else:
        print("refreshed; Editor is %s." % status.get("state"))
    return EXIT_OK


def cmd_play(bridge: Bridge, options) -> int:
    if options.focus:
        try:
            bridge.result("editor.focus", timeout=10.0)
        except BridgeError:
            pass

    bridge.result("editor.playmode", {"action": options.action}, timeout=options.timeout,
                  retry_seconds=options.wait)
    if options.no_wait:
        print("requested play mode: %s" % options.action)
        return EXIT_OK

    # Each action has its own destination. Waiting for "ready" after starting Play mode would
    # wait forever, because a playing Editor is never "ready".
    destinations = {
        "start": {"playing", "paused"},
        "stop": {"ready"},
        "pause": {"paused"},
        "unpause": {"playing"},
        "resume": {"playing"},
        "step": {"paused"},
        "toggle": None,
    }

    # Entering or leaving Play mode reloads the domain, so ride it out before reporting.
    time.sleep(0.5)
    status = bridge.wait_until_settled(destinations.get(options.action), timeout=options.timeout)
    if options.json:
        emit(status, True)
    else:
        print("%s: playing=%s paused=%s" % (options.action, status.get("isPlaying"), status.get("isPaused")))
    return EXIT_OK


def cmd_test(bridge: Bridge, options) -> int:
    """
    Start a test run and follow it to the end.

    Polling, rather than one blocking call, because a run spans many frames and a PlayMode run
    reloads the domain twice, dropping the connection each time. The run's state lives in a file on
    the Editor side, so a dropped connection loses nothing.
    """
    args: Dict[str, Any] = {"mode": options.mode}
    if options.filter:
        args["filter"] = options.filter
    if options.category:
        args["categories"] = options.category
    if options.assembly:
        args["assemblies"] = options.assembly

    started = bridge.result("test.run", args, timeout=60.0, retry_seconds=max(options.wait, 15.0))
    run_id = started.get("runId")
    if not options.json:
        print("started %s (%s)" % (run_id, started.get("mode")))

    deadline = time.monotonic() + options.timeout
    status: Dict[str, Any] = {}

    while time.monotonic() < deadline:
        time.sleep(options.interval)
        try:
            status = bridge.result("test.status", {"runId": run_id, "tests": options.verbose},
                                   timeout=30.0, retry_seconds=60.0)
        except BridgeError as error:
            bridge._note(str(error).splitlines()[0])
            continue

        if status.get("finished"):
            break
        if not options.json:
            counts = status.get("counts") or {}
            print("  %s: %d done (%d failed)" % (
                status.get("status"), counts.get("total", 0), counts.get("failed", 0)
            ), flush=True)
    else:
        raise BridgeError("The test run did not finish within %gs." % options.timeout, EXIT_TIMEOUT)

    if options.json:
        emit(status, True)
    else:
        counts = status.get("counts") or {}
        for failure in status.get("failures") or []:
            print()
            print("FAILED %s" % failure.get("name"))
            for line in (failure.get("message") or "").strip().splitlines():
                print("    %s" % line)
            stack = (failure.get("stack") or "").strip().splitlines()
            if stack:
                print("    %s" % stack[0])
        print()
        print("%s: %d test(s), %d passed, %d failed, %d skipped in %.2fs" % (
            status.get("result", "?"), counts.get("total", 0), counts.get("passed", 0),
            counts.get("failed", 0), counts.get("skipped", 0), status.get("durationSeconds", 0) or 0
        ))

    return EXIT_COMMAND_FAILED if (status.get("counts") or {}).get("failed") else EXIT_OK


def cmd_focus(bridge: Bridge, options) -> int:
    result = bridge.result("editor.focus", timeout=options.timeout, retry_seconds=options.wait)
    emit(result, options.json)
    return EXIT_OK if result.get("focused") else EXIT_COMMAND_FAILED


def cmd_wake(bridge: Bridge, options) -> int:
    """
    Focus the Editor window without going through the bridge.

    The bootstrap case: a newly added package is only imported once the Editor has focus, and an
    Editor in Safe Mode is not running the bridge at all. Both need a nudge from outside.
    """
    wake = sibling("wake").wake

    result = wake(bridge.project)

    if result.get("focused") and options.until_ready:
        try:
            status = bridge.wait_until_settled(timeout=options.timeout)
            result["state"] = status.get("state")
            result["reachable"] = True
        except BridgeError as error:
            result["reachable"] = False
            result["waitError"] = error.message

    emit(result, options.json)
    return EXIT_OK if result.get("focused") else EXIT_COMMAND_FAILED


def cmd_doctor(bridge: Bridge, options) -> int:
    report: Dict[str, Any] = {"project": bridge.project, "cli": VERSION}

    instance_path = bridge.instance_path
    report["instanceFile"] = instance_path
    report["instanceFileExists"] = os.path.isfile(instance_path)

    if report["instanceFileExists"]:
        try:
            instance = bridge.read_instance(refresh=True)
            report["instance"] = instance
            report["processAlive"] = process_alive(int(instance.get("pid", 0) or 0))
        except BridgeError as error:
            report["instanceError"] = str(error)

    report["lockfile"] = os.path.isfile(os.path.join(bridge.project, LOCKFILE_RELATIVE))

    try:
        report["ping"] = bridge.result("bridge.ping", timeout=10.0)
        report["reachable"] = True
    except BridgeError as error:
        report["reachable"] = False
        report["pingError"] = str(error)

    if report.get("reachable"):
        try:
            report["compiler"] = bridge.result("script.compiler", timeout=20.0)
        except BridgeError as error:
            report["compilerError"] = str(error)

    report["diagnosis"] = diagnose(bridge, report)

    emit(report, True) if options.json else print(human(report))
    return EXIT_OK if report.get("reachable") else EXIT_NO_EDITOR


def package_installed(project: str) -> bool:
    """Embedded in Packages/, or a dependency in the manifest (git URL, registry, or file: path)."""
    if os.path.isfile(os.path.join(project, "Packages", PACKAGE_NAME, "package.json")):
        return True
    try:
        with open(os.path.join(project, "Packages", "manifest.json"), "r", encoding="utf-8") as handle:
            return PACKAGE_NAME in (json.load(handle).get("dependencies") or {})
    except (OSError, ValueError):
        return False


def diagnose(bridge: Bridge, report: Dict[str, Any]) -> str:
    """Turns the observations into the one sentence a reader actually wants."""
    if report.get("reachable"):
        return "The bridge is up and answering."

    assembly = os.path.join(bridge.project, "Library", "ScriptAssemblies", "NPTP.UnityBridge.Editor.dll")

    if not package_installed(bridge.project):
        return ("The %s package is not installed in this project: it is neither in the Packages "
                "folder nor listed in Packages/manifest.json, so there is nothing to connect to." % PACKAGE_NAME)

    if report.get("processAlive") is False:
        return ("No Editor is running for this project; the instance file is left over from a previous "
                "session. Open the project in Unity.")

    if not report.get("instanceFileExists") and not os.path.isfile(assembly):
        return ("The Editor has not compiled the package yet. Unity imports on focus, so run "
                "'ub wake --until-ready', or click the Editor window.")

    if not report.get("lockfile"):
        return ("No Editor appears to hold this project. Open it in Unity, then run "
                "'ub wake --until-ready'.")

    if os.path.isfile(assembly):
        return ("An Editor holds the project but the bridge is not answering. It is most likely "
                "compiling or reloading, in which case this clears by itself. If it persists, the "
                "Editor is probably in Safe Mode from a compile error, where no user assemblies load "
                "at all: run 'ub wake' and read the Console, or fix the errors and reopen.")

    return "An Editor holds the project but the bridge is not answering. Run 'ub wake' and look at it."


# --------------------------------------------------------------- offline compile check


def cmd_check(bridge: Bridge, options) -> int:
    """
    Compiles the package's editor sources outside Unity, using the compiler that ships with the
    Editor install. Catches a syntax or type error in seconds, without waiting for Unity to import,
    and without the risk of leaving the Editor in Safe Mode.
    """
    compile_check = sibling("check").compile_check

    sources_root = options.sources or os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "Editor")
    result = compile_check(bridge.project, os.path.abspath(sources_root), options.editor)

    if options.json:
        emit(result, True)
    else:
        print("compiler: %s" % result.get("compiler"))
        print("sources:  %d files" % result.get("sourceCount", 0))
        print("refs:     %d assemblies" % result.get("referenceCount", 0))
        for line in result.get("errors") or []:
            print(line)
        for line in result.get("warnings") or []:
            print(line)
        print("result:   %s" % ("ok" if result.get("ok") else "FAILED"))
    return EXIT_OK if result.get("ok") else EXIT_COMMAND_FAILED


# ------------------------------------------------------------------------- mcp mode


def cmd_mcp(bridge: Bridge, options) -> int:
    serve = sibling("mcp").serve

    serve(bridge)
    return EXIT_OK


# ------------------------------------------------------------------------ argument parsing


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="ub",
        description="Drive a running Unity Editor from the command line (Unity Bridge %s)." % VERSION,
    )
    parser.add_argument("--project", help="Unity project path. Defaults to the project containing the cwd.")
    parser.add_argument("--port", type=int, help="Override the port from the instance file.")
    parser.add_argument("--json", action="store_true", help="Machine-readable output.")
    parser.add_argument("--wait", type=float, default=0.0, metavar="SECONDS",
                        help="Keep retrying for this long while the Editor is unreachable or reloading.")
    parser.add_argument("--verbose", action="store_true", help="Explain retries and show extra detail.")
    parser.add_argument("--version", action="version", version="ub %s" % VERSION)

    # Shared flags, so "ub --json status" and "ub status --json" both work. SUPPRESS keeps an
    # unused subparser copy out of the namespace, where it would otherwise overwrite the value
    # given before the subcommand with its own default.
    common = argparse.ArgumentParser(add_help=False)
    common.add_argument("--project", default=argparse.SUPPRESS)
    common.add_argument("--port", type=int, default=argparse.SUPPRESS)
    common.add_argument("--json", action="store_true", default=argparse.SUPPRESS)
    common.add_argument("--wait", type=float, default=argparse.SUPPRESS, metavar="SECONDS")
    common.add_argument("--verbose", action="store_true", default=argparse.SUPPRESS)

    subparsers = parser.add_subparsers(dest="subcommand")

    status = subparsers.add_parser("status", parents=[common], help="Report the Editor's state.")
    status.add_argument("--timeout", type=float, default=30.0)
    status.set_defaults(handler=cmd_status)

    ping = subparsers.add_parser("ping", parents=[common], help="Check the bridge answers, without needing the main thread.")
    ping.add_argument("--timeout", type=float, default=15.0)
    ping.set_defaults(handler=cmd_ping)

    commands = subparsers.add_parser("commands", parents=[common], help="List the commands this Editor exposes.")
    commands.add_argument("filter", nargs="?", help="Only commands matching this text.")
    commands.add_argument("--group", help="Only this group, for example 'scene'.")
    commands.add_argument("--timeout", type=float, default=30.0)
    commands.set_defaults(handler=cmd_commands)

    run = subparsers.add_parser("run", parents=[common], help="Run any bridge command with key=value arguments.")
    run.add_argument("command", help="Command name, for example scene.hierarchy.")
    run.add_argument("args", nargs="*", help="key=value pairs. Values are parsed as json when possible.")
    run.add_argument("--args-json", dest="json_args",
                 help="A whole json object of arguments, merged over the key=value pairs.")
    run.add_argument("--timeout", type=float, default=120.0)
    run.set_defaults(handler=cmd_run)

    evaluate = subparsers.add_parser("eval", parents=[common], help="Compile and run a C# snippet in the Editor.")
    evaluate.add_argument("code", nargs="?", help="C# statements. Omit to read stdin.")
    evaluate.add_argument("--expr", action="store_true", help="Evaluate a single expression and print its value.")
    evaluate.add_argument("--file", help="Read the snippet from a file.")
    evaluate.add_argument("--using", action="append", help="Extra namespace to import. Repeatable.")
    evaluate.add_argument("--depth", type=int, default=3, help="How deep to serialise the returned value.")
    evaluate.add_argument("--timeout", type=float, default=120.0)
    evaluate.set_defaults(handler=cmd_eval, command_name="script.eval")

    logs = subparsers.add_parser("logs", parents=[common], help="Read the captured Editor console.")
    logs.add_argument("--after", type=int, default=0, help="Only entries after this sequence number.")
    logs.add_argument("--limit", type=int, default=200)
    logs.add_argument("--level", action="append", help="Filter by level. Repeatable or comma separated.")
    logs.add_argument("--errors", action="store_true", help="Errors, exceptions and assertions only.")
    logs.add_argument("--follow", action="store_true", help="Keep printing new entries.")
    logs.add_argument("--interval", type=float, default=1.0, help="Poll interval when following.")
    logs.add_argument("--stacks", action="store_true", help="Include stack traces.")
    logs.add_argument("--timeout", type=float, default=30.0)
    logs.set_defaults(handler=cmd_logs)

    wait = subparsers.add_parser("wait", parents=[common],
                                 help="Block until the Editor stops compiling, importing or reloading.")
    wait.add_argument("--state", action="append",
                      help="Wait for this state specifically, e.g. ready or playing. Repeatable.")
    wait.add_argument("--timeout", type=float, default=300.0)
    wait.set_defaults(handler=cmd_wait)

    recompile = subparsers.add_parser("recompile", parents=[common], help="Recompile scripts, then report compile errors.")
    recompile.add_argument("--timeout", type=float, default=600.0)
    recompile.add_argument("--errors-only", action="store_true")
    recompile.add_argument("--force", action="store_true",
                           help="Also force a full recompile, not just the files that changed.")
    recompile.add_argument("--stacks", action="store_true")
    recompile.add_argument("--while-playing", action="store_true",
                           help="Go ahead even in Play mode, where Unity defers compilation.")
    recompile.set_defaults(handler=cmd_recompile)

    refresh = subparsers.add_parser("refresh", parents=[common], help="Refresh the asset database and wait for the import.")
    refresh.add_argument("--asynchronous", action="store_true")
    refresh.add_argument("--while-playing", action="store_true",
                         help="Go ahead even in Play mode, where Unity defers importing.")
    refresh.add_argument("--timeout", type=float, default=600.0)
    refresh.set_defaults(handler=cmd_refresh)

    play = subparsers.add_parser("play", parents=[common], help="Enter, leave or step Play mode.")
    play.add_argument("action", nargs="?", default="start",
                      choices=["start", "stop", "toggle", "pause", "unpause", "step"])
    play.add_argument("--focus", action="store_true",
                      help="Focus the Editor first. An unfocused Editor barely ticks.")
    play.add_argument("--no-wait", action="store_true", help="Do not wait for the domain reload to settle.")
    play.add_argument("--timeout", type=float, default=300.0)
    play.set_defaults(handler=cmd_play)

    focus = subparsers.add_parser("focus", parents=[common], help="Bring the Editor window to the foreground.")
    focus.add_argument("--timeout", type=float, default=15.0)
    focus.set_defaults(handler=cmd_focus)

    test = subparsers.add_parser("test", parents=[common], help="Run the project's tests and report.")
    test.add_argument("--mode", default="EditMode", choices=["EditMode", "PlayMode"])
    test.add_argument("--filter", help="A test name or name prefix to run.")
    test.add_argument("--category", action="append", help="Only this category. Repeatable.")
    test.add_argument("--assembly", action="append", help="Only this test assembly. Repeatable.")
    test.add_argument("--interval", type=float, default=2.0, help="Seconds between status polls.")
    test.add_argument("--timeout", type=float, default=1800.0)
    test.set_defaults(handler=cmd_test)

    wake_parser = subparsers.add_parser(
        "wake", parents=[common],
        help="Focus the Editor window without the bridge. Use when the package is not loaded yet, "
             "or the Editor is in Safe Mode.")
    wake_parser.add_argument("--until-ready", action="store_true",
                             help="Then wait for the bridge to come up and report the Editor's state.")
    wake_parser.add_argument("--timeout", type=float, default=300.0)
    wake_parser.set_defaults(handler=cmd_wake)

    doctor = subparsers.add_parser("doctor", parents=[common], help="Diagnose the connection end to end.")
    doctor.add_argument("--timeout", type=float, default=30.0)
    doctor.set_defaults(handler=cmd_doctor)

    check = subparsers.add_parser("check", parents=[common], help="Compile the package's editor sources outside Unity.")
    check.add_argument("--sources", help="Source root to compile. Defaults to the package's Editor folder.")
    check.add_argument("--editor", help="Unity Editor install path. Defaults to the project's version.")
    check.add_argument("--timeout", type=float, default=300.0)
    check.set_defaults(handler=cmd_check)

    mcp = subparsers.add_parser("mcp", parents=[common], help="Serve the bridge over MCP on stdio.")
    mcp.add_argument("--timeout", type=float, default=120.0)
    mcp.set_defaults(handler=cmd_mcp)

    return parser


def main(argv: Optional[List[str]] = None) -> int:
    parser = build_parser()
    options = parser.parse_args(argv)

    if not getattr(options, "handler", None):
        parser.print_help()
        return EXIT_USAGE

    try:
        bridge = Bridge(options.project, options.port, quiet=not options.verbose)
        return options.handler(bridge, options)
    except BridgeError as error:
        print("ub: %s" % error.message, file=sys.stderr)
        if options.verbose and error.detail:
            print(json.dumps(error.detail, indent=2, ensure_ascii=False), file=sys.stderr)
        return error.code
    except KeyboardInterrupt:
        return 130
    except BrokenPipeError:
        return EXIT_OK


if __name__ == "__main__":
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    sys.exit(main())
