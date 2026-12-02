# Unity Bridge

Drive the Unity Editor from outside it — from a shell, a script, or an MCP client.

Unity 6 ships a first-party CLI and MCP integration. Unity 2020 and 2021 ship neither, so a tool
working in such a project can only edit files on disk and hope the result is what it intended. This package is
that missing layer: a local command server inside the Editor, and a client that talks to it.

Everything lives in this one package. Remove it and the project is exactly as it was; the only thing
it leaves behind is its own state folder under `Library/`, which is never version controlled.

---

## Installing

### From the git URL

In the Package Manager, **+ > Add package from git URL...**, and enter:

```
https://github.com/NPTP/unity-bridge.git
```

Or add it to `Packages/manifest.json` directly:

```json
{
  "dependencies": {
    "com.nptp.unity-bridge": "https://github.com/NPTP/unity-bridge.git"
  }
}
```

Append `#<branch, tag or commit>` to pin a version, for example
`https://github.com/NPTP/unity-bridge.git#v0.1.0`. Without one, Unity locks whatever commit was
current when it first resolved, in `packages-lock.json`; to take a newer one, remove that entry from
the lock file or re-add the package.

### Embedded

Alternatively, clone or copy the repository into the project as `Packages/com.nptp.unity-bridge`.
Unity treats it as an embedded package, which is the way to go when working on the bridge itself,
since a git install is read-only.

Either way, Unity imports it on the next focus and the Editor side starts itself; nothing else needs
wiring.

It needs the Test Framework package, which most projects already have — `package.json` declares it,
so UPM installs it if not, and leaves a newer one alone.

Unity 2020.3 or later; tested on 2020.3 and 2021.3. The differences between them — where the prefab
stage API lives, how the package list is read, build target settings, and the C# version snippets
compile as (8 on 2020, 9 from 2021.2) — are handled with `UNITY_*_OR_NEWER` directives, so the same
folder works in both. On Unity 6 the Editor-side package still works, but that version ships its
own CLI and MCP integration, so prefer those.

---

## Quick start

The Editor side starts itself as soon as Unity imports the package. Then, from the project root:

```
python Library/UnityBridge/ub.py status
```

That file is a launcher the Editor writes each time it loads the package. A git install lives in
`Library/PackageCache/com.nptp.unity-bridge@<hash>`, a folder whose name changes with every update,
so the launcher is the one path that stays put however the package was installed. It runs the real
CLI in the package's `Cli~` folder, and finds it even after an update the Editor has not loaded yet.
It only exists once the Editor has loaded the package at least once; for an embedded install,
`Packages/com.nptp.unity-bridge/Cli~/ub.py` works from the start.

`Cli~/ub.cmd` (Windows) and `Cli~/ub` (elsewhere) are shims for the same CLI. They suit an embedded
install, where `Cli~` can go on `PATH`; with a git install, alias `ub` to the launcher instead. The
examples below assume one or the other.

```
ub status                                  # what the Editor is doing right now
ub commands                                # everything this Editor exposes
ub commands --group scene --verbose        # one group, with argument documentation

ub run scene.hierarchy depth=3 components=true
ub run gameobject.create name=Probe primitive=Cube 'position={"x":0,"y":1,"z":0}'
ub run component.set target=Probe type=Rigidbody 'properties={"m_Mass":12.5}'

ub eval 'return Selection.gameObjects.Select(g => g.name).ToArray();'
ub eval 'UnityEngine.SceneManagement.SceneManager.GetActiveScene().name' --expr

ub logs --errors --stacks                  # the console, errors only
ub recompile                               # pick up edited scripts, report compile errors
ub test --mode EditMode                    # run tests, follow them, report failures
ub play start --focus                      # enter Play mode with the window in front
```

`--json` on any command gives machine-readable output; a failure prints a sentence to stderr
instead, and `--verbose` adds its detail as json. The exit code carries the kind: `0` success,
`2` usage, `3` no Editor, `4` Editor busy, `5` command failed, `6` timeout.

`--timeout` replaces the command's own limit rather than widening it, so a long job needs a long
one — `ub run build.player --timeout 3600`. A command cut short that way says so, and says what it
would have allowed itself, because the work usually carries on inside the Editor regardless.

---

## How it fits together

```
  ub / MCP client                  Unity Editor process
  ───────────────                  ────────────────────
  ub.py  ─── TCP 127.0.0.1 ──────► BridgeServer      (connection threads)
                                        │
                                   BridgeDispatcher  (marshals to the main thread)
                                        │
                                   commands          ([BridgeCommand] static methods)

                                   BridgeConsole ──► Library/UnityBridge/console.ndjson
                                   BridgeServer  ──► Library/UnityBridge/instance.json
```

**Transport is raw TCP, not HTTP.** `HttpListener` on Windows goes through `http.sys`, which wants
an administrator URL reservation; a tool that needs elevation to start is a tool nobody keeps. One
request is one line of JSON, one response is one line of JSON.

**Loopback only, and token gated.** The server binds `127.0.0.1` and every request must carry the
token from `Library/UnityBridge/instance.json`, which is regenerated per Editor session. It grants
exactly what the person running the Editor already has, to processes already running as them.

**Everything the bridge writes lives under `Library/`,** which is per machine and not version
controlled. Removing the package leaves nothing behind but that folder.

### Things that are harder than they look

- **Almost all of Unity's API is main thread only.** Connection threads never touch it; they queue a
  delegate and block on the Editor's update loop. The few commands that answer off the main thread
  on purpose — `bridge.ping`, `console.read`, `test.status`, `script.eval`'s compile step — are the
  ones that must work *while* the Editor is busy, and they use no Editor API at all.

- **Domain reloads destroy everything in memory.** Recompiling, entering Play mode and leaving it
  all tear down the AppDomain, taking the server's threads and every static field with it. So the
  console is mirrored to a file rather than buffered, test runs and package requests record to a
  file as they go, and the client treats "connection refused" as "still reloading" until its
  deadline rather than as failure.

  A package request is the sharp case: a resolve that succeeds reloads the domain, so the thing you
  would ask about is gone precisely when it worked. `package.status` reads its record from the file,
  and a record still marked in flight at the next load is settled against the registered package
  list — so success is reported as success rather than as silence.

- **An unfocused Editor barely ticks.** Its update loop slows and the Game view renders lazily, so a
  Play mode check can look frozen. `ub play --focus` and `editor.focus` raise the window first; `ub
  wake` does it without needing the bridge at all.

- **Play mode defers imports and compilation.** `ub refresh` and `ub recompile` say so and stop,
  rather than appearing to hang. `--while-playing` overrides.

- **Editing bookkeeping refuses in Play mode.** `Undo`, `MarkSceneDirty` and `SetDirty` throw "This
  cannot be used during play mode", which would throw out of every mutating command just when a
  caller is driving a running game. `BridgeEditing` does that bookkeeping while editing and skips it
  while playing, so the same commands work in both. A change made in Play mode is discarded when
  Play mode ends, exactly as one made by hand would be.

---

## The command surface

`ub commands` is the authority; this is the shape of it.

| Group | What it covers |
|---|---|
| `bridge` | ping, command discovery, restart |
| `editor` | status, refresh, recompile, save, Play mode, menu items, focus, defines |
| `console` | read captured output, clear, write a marker |
| `script` | **eval** and **run**: arbitrary C# compiled against the live Editor |
| `asset` | find, info, dependencies, reverse references, create, move, copy, delete, import, read and write text, inspect and set serialised properties, labels, guids |
| `scene` | list, open, save, new, close, set active, hierarchy dump |
| `gameobject` | create, delete, find, inspect, set, duplicate, add and remove components |
| `component` | inspect, set, invoke a method |
| `prefab` | instantiate, create, apply, revert, overrides, open and close the stage, unpack |
| `selection` | get, set |
| `test` | run, status, cancel, list, runs |
| `capture` | camera, scene view, game view, to PNG |
| `package` | list, add, remove, status |
| `build` | targets, player, build settings scenes |
| `project` | info, layers and tags |

### Addressing things

One selector vocabulary works everywhere a target is taken:

| Form | Means |
|---|---|
| `Root/Child/Leaf` | hierarchy path in a loaded scene or the open prefab stage |
| `Leaf` | first object with that name, breadth first |
| `@12345` | instance id, as every command that reports an object returns |
| `Assets/Path/Thing.prefab` | asset path |
| `guid:0123…` | asset guid |
| `SceneName::Root/Child` | hierarchy path qualified by scene, for multi-scene setups |

### Reading and writing object state

`component.inspect` and `component.set` go through `SerializedObject`, the same path the Inspector
uses. That is deliberate: it records undo, marks the object dirty so the change is saved, and routes
a change on a prefab instance into an override instead of quietly losing it. Property paths
round-trip, so what `inspect` reports, `set` accepts:

```
ub run component.inspect target=Player type=Rigidbody
ub run component.set target=Player type=Rigidbody 'properties={"m_Mass":12.5,"m_UseGravity":false}'
```

Every mutating command registers with `Undo`, so a client's work behaves like a person's and can be
reversed by hand.

### script.eval

The escape hatch. Snippets are compiled by the Roslyn that ships inside the Unity install
(`Data/DotNetSdkRoslyn` on 2021, `Data/Tools/Roslyn` on 2020), against the assemblies the running Editor has loaded — so project code,
package code and editor-only API are all in scope, at the versions actually loaded.

```
ub eval 'return GameObject.FindObjectsOfType<Camera>().Select(c => c.name).ToList();'
ub eval --file Tools/some-batch-job.cs
ub run script.run path=Tools/Migration.cs entry=Migration.Run
```

`return` a value and it is serialised into the result. Anything the snippet logs comes back with it.
Compilation happens off the main thread, so a slow build does not freeze the Editor; only the
invocation is marshalled onto it. Identical snippets are cached.

Turn it off per machine under **Window > Unity Bridge** if you would rather it were not available.

---

## Tests

A run spans frames, and a PlayMode run reloads the domain twice, so `test.run` hands back a run id
and `test.status` reports on it. `ub test` does the polling:

```
ub test --mode EditMode
ub test --mode PlayMode --filter MyNamespace.MyTests
```

Results are written to a file as the run goes, so a dropped connection loses nothing, and
`test.status` answers off the main thread, so it works while tests are running.

**PlayMode runs and `playModeStartScene`.** A project may set
`EditorSceneManager.playModeStartScene` to force a bootstrap scene to load first — this one does.
The PlayMode test runner creates its own scene and enters Play mode expecting to land in it; an
override replaces that scene, the runner's driver goes with it, and the run never starts. From the
outside it looks like a hang, with the game running happily. `test.run` therefore clears the
override for the duration of a PlayMode run and restores it afterwards. Pass `keepStartScene=true`
to leave it alone.

This Unity version's test API has no way to stop a run, so `test.cancel` abandons the record and
leaves Play mode. Without it a run that never starts would block every later run.

---

## MCP

```
ub mcp
```

Serves the same surface over MCP on stdio, with tool schemas generated from whatever commands the
live Editor reports — including any the project adds itself. `scene.open` becomes
`unity_scene_open`. Three composites handle the multi-step flows that need client-side polling:
`unity_wait_until_ready`, `unity_recompile_and_report`, `unity_refresh_and_report`.

Register it in `.mcp.json` at the project root:

```json
{
  "mcpServers": {
    "unity-bridge": {
      "command": "python",
      "args": ["-I", "Library/UnityBridge/ub.py", "mcp"]
    }
  }
}
```

The path is relative to the project root, which is where an MCP client starts the server, and is the
launcher described under Quick start, so it survives package updates. Swap `python` for `python3` or
`py -3` if that is what the machine has; for an embedded install, `Cli~/ub-mcp.cmd` is a Windows shim
that picks for itself. A project-scoped server needs approval the first time each person opens
the repository.

Prefer the CLI where a shell is available: it covers the same ground with less ceremony.

---

## Extending it

A command is a static method taking and returning `Json`. The bridge assembly is auto-referenced, so
the project's own editor code can add to the surface without touching this package:

```csharp
using NPTP.UnityBridge;

internal static class MyProjectCommands
{
    [BridgeCommand("myproject.rebuild_atlases", Mutating = true,
        Summary = "Repack every sprite atlas and report what changed.")]
    [BridgeArg("dryRun", Type = "boolean", Default = "false")]
    public static Json RebuildAtlases(Json args)
    {
        bool dryRun = args["dryRun"].AsBool(false);
        return Json.Object().Set("rebuilt", 0).Set("dryRun", dryRun);
    }
}
```

It appears in `ub commands`, as an MCP tool, and in the generated schemas, with no further wiring.

Set `MainThread = false` only for a command that touches no Unity API, and set `Mutating` honestly:
clients use it to tell reads from writes.

Declare every argument the command reads. An argument a command does not take is ignored rather
than refused, so a wrong name answers a question nobody asked — `gameobject.find name=Thing` quietly
becomes `gameobject.find`, which lists the scene roots. The reply carries a warning naming the
argument and listing the ones that exist, but that only works for arguments the command declared.

---

## When it will not connect

```
ub doctor
```

reads the instance file, checks whether the Editor process is alive, checks the lockfile, tries the
connection, and ends with one sentence saying what it thinks is wrong.

The three causes worth knowing:

- **The package has not been imported yet.** Unity imports on focus. `ub wake --until-ready` raises
  the window and waits.
- **The Editor is compiling or reloading.** The server is genuinely gone for those seconds. Any
  command with `--wait <seconds>` rides it out.
- **The Editor is in Safe Mode.** A compile error anywhere in the project stops *all* user
  assemblies loading, this package included, so there is nothing listening and nothing to ask. Fix
  the errors on disk; `ub check` compiles this package's own sources without Unity, which is the
  fast way to be sure they are not the cause.

```
ub check
```

compiles the package's editor sources with the Editor's own compiler, outside Unity, in a couple of
seconds. Worth running before letting Unity see a change to this package, because a compile error
here takes the bridge down with it.

It checks against the project's own Unity version by default. `--editor` points it at another
install instead, with that version's defines, references and C# version, so a change can be
checked against every supported version from one project:

```
ub check --editor "C:\Program Files\Unity\Hub\Editor\2020.3.49f1"
ub check --editor "C:\Program Files\Unity\Hub\Editor\2021.3.45f2"
```

---

## Layout

The repository root is the package root, which is what lets Unity install it from the git URL.

```
com.nptp.unity-bridge/
  package.json
  Editor/                      the command server and commands
    BridgeServer.cs            TCP listener, request framing, token check
    BridgeDispatcher.cs        main thread marshalling
    BridgeConsole.cs           console mirrored to a file
    BridgeScriptCompiler.cs    C# compiled with the Editor's own Roslyn
    BridgeSerialized.cs        SerializedObject read and write
    BridgeObjects.cs           selector resolution
    BridgeValues.cs            value to json, both directions
    BridgeTestRunner.cs        file-backed test runs
    BridgeWindow.cs            Window > Unity Bridge
    Commands/                  the command surface
  Cli~/                        hidden from Unity's asset database
    ub.py                      the CLI
    mcp.py                     the MCP server
    check.py                   offline compile check
    wake.py                    focus the Editor without the bridge
```

---

## License

MIT. See [LICENSE.md](LICENSE.md).
