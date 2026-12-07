# Agent History Sync Operations

## Muse while WSL is stopped

On Windows, the session manager and viewer can read Muse directly from a stopped WSL 2 distribution's `ext4.vhdx`. The application discovers registered disks without starting WSL. This requires the Windows version of 7-Zip installed in its standard `Program Files/7-Zip` directory (tested with 24.06). If it is missing or the disk cannot be read, the Muse status explains the problem; other agent histories remain available.

Running distributions use the normal filesystem path. Stopped distributions use a read-only disk source, including when `MUSE_HOME` names a `\\wsl$\...` or `\\wsl.localhost\...` directory. Automatic disk discovery recognizes `~/.local/share/muse`; an explicit home can select a different location. WSL 1 does not use this disk fallback. Reopen the application after changing whether WSL is running.

Disk mode reads the file listing and optional native title index first. It extracts only the selected session journal into a temporary directory and removes that directory after reading. It does not mount the disk, start Linux, copy the entire image, or maintain a persistent transcript cache. Subagents are grouped beneath their parent. Unindexed sessions display their IDs; listing them does not require extracting their journals.

Disk-backed sessions show a read-only label. They can be viewed, exported, or copied to another configured agent without starting WSL or changing the source disk. Copying Muse asks for the destination agent and a local project folder; `/mnt/<drive>/...` workspace paths are mapped to Windows paths when available. Deletion from the stopped disk remains unavailable; the manager explains that the original session must be deleted in Muse after starting WSL. Background full-text indexing skips disk-backed sessions to avoid extracting the whole history; search within an opened conversation works normally. If WSL starts or the disk changes during a read, refresh/reopen instead of using a stale disk snapshot.

## Prerequisites

Agent History Sync runs on Windows. Install `git`, GitHub CLI (`gh`), and the agents you sync (Codex, Grok CLI, Claude Code, Continue, and/or Kimi Code CLI), then authenticate `gh`. Setup accepts only HTTPS GitHub repository URLs. The **data** repository must already exist, be private, and be empty for `init` (recommended name: `agent-history-sync-data`).

The public command is `agent-sync`. For compatibility with existing installations, the installer deliberately keeps `agent-sync.exe` under `%LOCALAPPDATA%\Programs\CodexHistorySync`, while application state remains under `%LOCALAPPDATA%\CodexHistorySync`. These are separate directories; upgrading does not migrate or rename either one.

Passphrases are accepted only from an interactive console with hidden input. They are never accepted as command-line arguments, written to configuration, or printed. Keep the passphrase in a password manager: the DPAPI cache is tied to the current Windows user and cannot recover a forgotten passphrase on another device.

## Setup

Initialize an empty private repository:

```powershell
agent-sync init https://github.com/OWNER/REPOSITORY.git
```

`init` checks both private visibility and repository emptiness before prompting twice. It creates a random repository ID, device ID, and Argon2id salt; derives the repository key; and publishes the authenticated manifest and encrypted empty index in one initialization commit. It checks emptiness again immediately before publication to reject a concurrent initializer. Only after that commit succeeds does it cache the key with DPAPI and write local configuration and state.

If the remote commit succeeds but local caching fails, do not initialize again. The remote is valid and can be recovered with `join`.

On another Windows profile, first preview the import:

```powershell
agent-sync join https://github.com/OWNER/REPOSITORY.git
```

The join command verifies private visibility before prompting once. It pins the current branch SHA, reads and authenticates the manifest and encrypted index at that exact SHA, runs the disposable Codex compatibility probe with a controlled synthetic session, and prints authenticated planner-derived local, remote, pending, and conflict counts. It makes no persistent key, configuration, state, conflict-evidence, or Codex-history change during this dry run, and the pending in-memory key is zeroed when the command ends.

Apply the first import only after reviewing the counts:

```powershell
agent-sync join https://github.com/OWNER/REPOSITORY.git --apply
```

Wrong passphrases, tampered metadata, unsupported schema, failed visibility checks, failed compatibility probes, or a branch update after authentication stop before persistent join state or history imports. The applied join reports and returns exit code 4 from the actual pull result if conflicts are discovered after the preview.

## Manual synchronization

```powershell
agent-sync sync   # bidirectional
agent-sync pull   # download/apply only; never publish local history
agent-sync push   # publish only; never replace local history
```

All three commands call the same `SyncEngine` used by automation. Each command disposes its temporary engine after the operation, serializing with any active work and zeroing the engine-owned repository-key copy. Output contains only revisions, object counts, and byte sizes.

After the counter line, each run prints what the scan actually holds — a `local=` total with its size, then one line per agent that owns sessions on this machine:

```
revision=8a50fd1b uploaded=12 downloaded=0 deleted=0 conflicts=0 skipped-oversized=0 skipped-no-agent-home=0
local=1046 size=1.9 GiB
  codex=1002 size=1.6 GiB (active=1001 archived=1 attachments=0)
  grok=39 size=366 MiB
  claude=5 size=5.0 MiB
```

The numbers come from the same scan the plan was built on, so they describe exactly what the run compared. An agent with no local sessions is omitted entirely: a machine without Grok must not read as one whose Grok sessions all vanished. Sizes are plaintext bytes on disk, not the encrypted payload the remote stores.

### Sessions belonging to an agent this machine does not have

A repository shared between machines carries sessions from every agent any of them runs. A machine that has never installed one of those agents has nowhere to put its sessions: there is no `%USERPROFILE%\.grok\sessions` to write into, and inventing one would create a history directory for a program that is not there.

Those downloads are deferred rather than failed. They are counted in `skipped-no-agent-home=N`, named by agent in the progress line while the run is staging, and summarized in a `warning:` line afterwards. Everything else in the run — every other agent's sessions, every upload — proceeds normally, and a deferred session is deliberately kept out of the synchronization baseline so the next run plans it again. Install the agent (or create its history directory) and the very next `agent-sync sync` brings those sessions down.

The same machine also never reports that agent's sessions as deleted. A kind nobody scanned is recorded as uncertain, exactly like a kind whose scan failed, because an absence is only a deletion when somebody looked. Without that, uninstalling an agent on one machine published tombstones for every session of that agent it had ever synchronized, and the next pull erased them on all the others.

Before this was so, a single session from an agent the machine lacked aborted the whole synchronization with `Claude paths are not configured.`, and no part of the repository arrived.

### Subagent threads are not synchronized

A Codex session whose `session_meta` payload carries `thread_source: "subagent"` or a `source.subagent` object is a subagent thread. The terminal manager and portable search catalog hide these. The desktop viewer can reveal them under their parent; the sync scanner still excludes them and reports `excluded=N` on the `local=` line. On a machine that runs subagents heavily they can be the large majority of both session count and disk use.

An excluded session is **not** a deleted one. It stays on disk, keeps its baseline version, and never produces a tombstone — publishing one would erase that transcript on every other device that pulls. The practical consequence is that subagent sessions already published by an earlier version stay on the remote: they are no longer refreshed, and nothing removes them. Reclaiming that space means deliberately deleting those objects, which propagates as a deletion to every device; treat it as a separate, explicit operation rather than a side effect of upgrading. A successful operation records its last successful remote revision. Conflicts are preserved as encrypted evidence and return exit code 4; they are never resolved by overwriting live history implicitly.

If Codex or Grok locks a session after the stable scan but before encryption, Windows sharing/lock violations defer only that session. Other eligible objects are still published, and the locked session remains pending for a later run. Other I/O failures remain fatal.

### Synchronizing while Codex is open

`sync`, `pull`, and `join --apply` never wait for all Codex processes to exit. While
Codex is running, local Codex imports, replacements, archive moves and deletions are
deferred. Uploads and work on other agents and annotations can continue. The progress
message and `deferred-active=N` result say how many local changes remain pending;
their previous baseline is preserved so the next sync can retry them.

This first implementation is conservative: the process detector cannot reliably tell
which thread is open, so it defers **all local Codex changes**, including new imports,
even when a named profile uses a separate history directory. It does not claim that
every deferred conversation is active. Close Codex and sync again to apply them.
If Codex starts after planning, the final write checks stop the operation promptly;
they never wait indefinitely or overwrite history merely to finish a sync. An interrupted
rollback that still needs to change Codex history preserves its recovery journal for a
later run after Codex exits.

Interactive `sync`, `push`, and `pull` print elapsed phase updates for lock acquisition, bounded-parallel local scanning, remote metadata fetch, index authentication, planning, staging, publication, local application, and state persistence. Codex and Grok scans run concurrently, with at most eight session bodies processed concurrently inside each scanner. For an unchanged repository, the engine authenticates the encrypted index and verifies that its opaque IDs exactly match the materialized object filenames; ciphertext bytes are loaded, hashed, decrypted, and plaintext-hash checked lazily only for objects required by download or conflict actions.

Each successful publish rewrites `main` to a **single orphan commit** (force-with-lease against the CAS baseline). Previous commits become unreachable so GitHub can reclaim old encrypted blobs; the repository is a snapshot store, not an append-only audit log. `main` therefore has exactly one commit and no parent: there is no history to prune, and no oldest commit to delete.

### Mirror maintenance

The remote reclaims its orphaned blobs on its own. The local mirror under
`%LOCALAPPDATA%\CodexHistorySync\repositories\<id>\git` does not: every publish orphans the previous snapshot, but the mirror's reflog keeps those objects reachable and nothing drops them. Measured on one machine, that was 2.9 GB of pack files behind a 194 MB snapshot, with 4386 objects unreachable once reflogs were discounted.

Every third successful publish therefore expires the mirror's reflog entries and prunes what they held. The counter lives in `maintenance.json` beside `state.json`. Maintenance is opportunistic: a failure is swallowed, the counter is only reset once the collection succeeds, and a publish that already landed is never failed by it.

It touches this machine's mirror only. The remote keeps exactly the snapshot it already had, no object is removed from the index, and no other device observes anything — the pruned objects are ones the current snapshot no longer references.

## Session viewer

The desktop manager and viewer load each agent independently. Ready histories appear while other agents are still loading; the status line names pending or unavailable sources. An agent with no local history is skipped. Reading retained history does not require its executable to be installed. With no histories, the window displays an empty-state message. This local catalog does not publish deletions when an agent disappears.

Muse's main list includes the flat or dated main session directories, excluding nested `subagent` and tool-output directories. Titles come from the optional native `session-index.db`, opened read-only. Missing, incompatible or corrupt indexes fall back to bounded transcript metadata reads, cached until the transcript size or modification time changes. Large transcripts are not marked unreadable merely because they exceed the metadata read limit. In the viewer, **Show subagents** reads only the selected Muse conversation's descendants.

Muse can be located with `MUSE_HOME` (or `MUSE_CODE_HOME`). Automatic discovery checks native homes, then running WSL distributions using their actual Linux home directory; it does not assume the Windows account name or start stopped distributions. If no live Muse home is found, registered stopped WSL 2 disks are inspected through 7-Zip as described above. Windows histories still load when WSL is absent or its disk cannot be read.

Read what is inside a session without opening its native file:

```powershell
agent-sync --sessions
```

This opens an Avalonia desktop window. Conversations from Codex, Grok, Claude and Continue appear newest first, with an agent selector and list filter. It never opens the sync repository or writes sync state. Only **Suggest title**, when a model endpoint has been configured, sends conversation text to that endpoint.

For a selected Codex conversation, **Show subagents** reveals a nested tree beneath that parent. Selecting another top-level chat resets the toggle. Explicit native parent IDs establish the tree; similarly named chats and ordinary forks are not treated as subagents. Active and archived local JSONL files are inspected. A missing transcript cannot be reconstructed from a completion notification, and children that are absent from this machine will not appear.

Codex messages, tool calls, tool results and completion notifications are shown in native order. Technical entries start collapsed. Large entries are split into display pages; **Copy**, search and export use the whole available text. An incomplete JSONL record is skipped with a visible warning. **Refresh** reads a new snapshot of active conversations.

| Control | Action |
|---|---|
| Left search field | Filter chat titles/IDs; when the local index is ready, also match portable conversation text |
| Ctrl+F / Cmd+F | Focus transcript search |
| Enter / Find | Search messages and tool input/output; optionally include the parent and all nested subagents |
| Result row / F3 / Shift+F3 | Navigate to a match, reveal its subagent, expand its tool entry and select the matching text |
| Export Markdown | Choose a folder and write the selected conversation to a new Markdown file |
| Export chat + subagents | Choose a folder and create a new family directory with individual transcripts and `index.md` |
| Edit title / Suggest title | Edit annotations or review a model-generated draft before saving |
| Delete… | On Windows, explicitly delete the selected top-level transcript after confirmation; keep its subagent files |
| F5 / Refresh | Refresh local conversations |

Transcript search is literal and case-insensitive, including tool input/output; results are capped at 10,000 with a message to narrow the query. It does not add subagents or tool output to the shared portable FTS/MCP catalog. Exports include all available message/tool text and read warnings, use fresh destinations, and never overwrite earlier exports. A failed family export does not publish a partial directory.

The TUI implementation and tests remain in source, but there is no `--sessions-tui` command. `--manage` keeps its existing terminal interface. The desktop layer targets `net10.0` without a Windows-specific UI dependency. Windows is validated locally; Linux/macOS packaging and native execution require checks on those platforms. On non-Windows systems the viewer offers reading, search, annotations and export, but no local delete; the Windows-only synchronization infrastructure is unchanged.

### Corpus search

```powershell
agent-sync search <query>
```

The same local catalog from the command line. It scans native session homes, updates `%LOCALAPPDATA%\CodexHistorySync\catalog.db` (SQLite FTS5 over portable user/assistant text), and prints matching agent, session id, title, and a snippet. It does not construct Git, GitHub, or the sync engine. Exit code 0 means hits, 1 means none, 2 is usage. Tool calls, reasoning, and native paths are not indexed and are not printed. The catalog is local to this machine; it is not the encrypted remote snapshot.

Every screen carries the same header: the name, the version, and the seven-character commit the build came from. `agent-sync --version` prints the same pair.

The portable corpus used by CLI search, MCP and cross-agent copying contains user and assistant turns only. Reasoning, tool calls/results and technical wrappers are absent from that portable model. The desktop Codex transcript reader is separate and includes tool calls/results without exposing reasoning or system/developer instructions.

A wrapper is dropped by itself, not with the turn around it. Claude Code puts editor and reminder context in its own block ahead of the text a person typed, and judging the blocks as one string used to drop the question along with the wrapper - which is how a session could read as the assistant talking to itself.

Unreadable sessions show an explanation in the viewer. The terminal manager continues to mark them with `!` and block copying.

### Titles of your own

A title of your own is shown above the conversation of the session it belongs to, ahead of its description. When the agent left no name of its own, it also becomes the row in the list; when the agent did name the session, that name keeps the row and the line above the conversation is where your title is read.

Sessions arrive named by the agent that wrote them, or not named at all. Codex, Grok, and Claude titles are used as they are; where an agent left nothing, the row falls back to the first user message or the bare id, and that is what a title of your own replaces. An official name is never overwritten.

**Suggest title** asks the configured model for a draft; **Edit title** opens the same fields for typing. Saving writes one file per session under `%LOCALAPPDATA%\CodexHistorySync\annotations` and never into an agent home.

Titles and descriptions synchronize with everything else, so a session named on one machine arrives named on the others - read [the upgrade gate](#upgrade-every-machine-before-the-first-annotation-push) before the first push that carries one.

Titling is off until an endpoint is configured, and there is no default endpoint. Turn it on with the command:

```powershell
agent-sync titles set http://100.105.87.52:11434
agent-sync titles set http://100.105.87.52:11434 --model gpt-oss:20b --language ru
```

```powershell
agent-sync titles          # what it is pointed at right now, or that it is off
agent-sync titles test     # ask the endpoint to name a sample session
agent-sync titles off      # turn it off again
```

The endpoint is an Ollama-compatible host; `/api/chat` is appended to it. Only `localhost`, a loopback address, and private addresses are accepted, and an address that is neither is refused **when it is typed** rather than stored and ignored later - see [the titling boundary](security.md#session-titling-boundary) for the exact list and for what is sent. `--model` defaults to `qwen3:8b`. `--language` is `auto`, `ru`, or `en`; `auto` answers in whatever language the transcript is in.

`titles test` is the check worth running first: it sends a sample transcript the whole way and prints the title that came back with the seconds it took, so a box that is reachable but cannot start a model is told apart from one that answers.

The command writes `%LOCALAPPDATA%\CodexHistorySync\titles.json`. Editing that file by hand still works and is read the same way, but the command is the supported way in: it validates the address before it stores it.

`AGENT_SYNC_TITLE_ENDPOINT`, `AGENT_SYNC_TITLE_MODEL`, and `AGENT_SYNC_TITLE_LANGUAGE` override the file for one shell, which is the quickest way to try another model without changing the stored configuration. `agent-sync titles` says so when one of them is set:

```powershell
$env:AGENT_SYNC_TITLE_MODEL = "gpt-oss:20b"; agent-sync --sessions
```

Reasoning is turned off in the request. A thinking model spends most of its wall clock and most of its token budget on it, and a budget spent thinking comes back as an empty answer - measured on one real session, 9.8 seconds against 38.5 with reasoning on, same model, and a sharper title. A model without a thinking mode ignores the flag.

Naming runs asynchronously while the window stays usable. Closing the window cancels the request; a draft for a conversation that is no longer selected is discarded. An unavailable endpoint produces a status message, and `agent-sync titles test` provides detailed diagnostics.

Copying between agents stays in `--manage`: it needs the destination prompt that screen already has.

## Local cross-agent session manager

Start the manager with:

```powershell
agent-sync --manage
```

It is a local-only tool: it does not construct the Git/GitHub sync runtime, contact the network, open the configured repository, or write sync state, conflict evidence, tombstones, or background-task configuration. It reads only the native Codex and Grok session homes and performs an explicit local copy or local delete when requested.

The screen has separate **Codex** and **Grok** panels. Each panel shows **Title** and **Last modified** columns; `*` marks a session that is actually open and `!` marks one that cannot safely be read. A leftover agent process does not mark the whole column. Grok uses `active_sessions.json` plus a live `grok` PID; Codex uses a held `thread-writer-locks/*.lock`. Copy and delete remain blocked only for those starred rows. Use `Up`/`Down` to select, `Left`/`Right` to change panels, `C` to copy, `Delete` to request deletion, `R` to refresh, `Q` to exit, and `Esc` to exit when no search filter is active.

Press `/` to search both panels by session title without reading conversation content. Filtering updates as you type and ignores case. `Backspace` edits the query, `Enter` keeps the current filter and returns to list navigation, and `Esc` clears the filter. An active query is shown below the panels; a panel with no matches displays `No matching sessions`.

Each refresh scans the Codex and Grok homes concurrently under one bounded-read limit. It reads only the bounded metadata needed to build the catalog; full native conversation parsing is deferred until the user selects a copy or delete action.

Native Codex sessions explicitly marked as subagents (including spawned workers, reviewers, nested workers, and guardians) are internal implementation records and are excluded from the manager. Their files remain untouched. Grok sessions are not classified heuristically from names, paths, or message text.

`C` converts the selected readable, inactive session into the other agent's native format. The copied conversation keeps its title, created timestamp, and ordered user/assistant turns. Copy skips IDE wrapper turns (environment context, files-mentioned headers, and similar) and keeps the catalog title when the source title would be a wrapper. The destination last-modified time is the copy time so the new row sorts as the newest session. System, reasoning, and tool content are omitted. The destination is always a newly generated native session identifier: the source remains unchanged and an existing destination session is never overwritten. Before a Codex destination is published, a configured or discovered Codex executable is checked with the disposable-profile compatibility probe; an automatically unavailable executable is the only normal case in which that probe is skipped.

A Grok destination is a native package the Grok CLI can resume: a UUID v7 session id, `chat_history.jsonl` with Grok `type:text` user content, `summary.json` including `current_model_id` and `title_is_manual`, plus `updates.jsonl`, `rewind_points.jsonl`, `signals.json`, and `plan.json`. Cloud sync still stores only the compact `chat_history` + `summary` package.

Copy and delete refuse an active, unreadable, malformed, changed, or out-of-root session. The manager rechecks activity and the exact source immediately before the final action. `Delete` first asks for confirmation and removes only the selected local native session: the selected Codex JSONL file or the selected Grok native session directory. It does not publish a deletion or write a tombstone. **Local deletion may be restored by sync** on a later pull or bidirectional synchronization.

A successful copy shows `Copied.`. Copy failures use a fixed safe reason when one is known (`Active sessions cannot be copied.`, `This session cannot be copied.`, `The session changed. Copy was cancelled.`, `Grok is not available.`, `Codex is not available.`, or `Codex rejected the copied session.`); otherwise they show `Copy failed for session …`. Refresh and delete failures stay on `Session refresh failed.` and `Delete failed for session …`. None of these messages display native paths, conversation content, or raw exception details. The same outcome is appended to `%LOCALAPPDATA%\CodexHistorySync\logs\session-operations.log` (UTC timestamp, operation, agent/session id and title, destination, `OK`/`FAIL` and the safe UI reason) so a failed copy can be diagnosed after the manager window is closed.

Before hashing and upload, each session JSONL is reduced deterministically to a compact rediscovery view:

- drop bulk runtime records (`compacted`, `turn_context`, `world_state`, inter-agent metadata, `event_msg`);
- drop heavy tool I/O payload types (`function_call_output`, `custom_tool_call_output`, `patch_apply_*`, `reasoning`, …);
- replace embedded photos with `[image omitted]`;
- truncate remaining long strings to 2 KiB with a length marker.

`session_meta` and user/assistant message text are kept. Local Codex files on disk are not modified; only the synchronized view is smaller.

## Grok CLI sessions

When `%USERPROFILE%\.grok\sessions` exists, `agent-sync` also inventories Grok CLI sessions. Each session is stored as one encrypted package under logical id `g-<uuid>` containing:

- normalized `chat_history.jsonl` (system/tool lines dropped; long content truncated);
- `summary.json` when present.

Terminal logs, locks, sqlite, and recap caches under the session folder are **not** synchronized. On import, packages are written back to  
`%USERPROFILE%\.grok\sessions\<url-encoded-cwd>\<uuid>\`.

GitHub still rejects individual blobs larger than 100 MiB. After reduction, payloads larger than ~95 MiB are skipped on upload (`skipped-oversized=N`) and remain local-only.

## Claude Code sessions

When `%USERPROFILE%\.claude\projects` exists, `agent-sync` also inventories Claude Code sessions. Each session is one encrypted package under logical id `cl-<uuid>` containing the transcript JSONL together with the session's own `cwd` and the literal project directory name.

Set `CLAUDE_CONFIG_DIR` to point at a different Claude home, the same way `GROK_HOME` and `CODEX_HOME` work. Nothing outside `projects/` is read or synchronized — not `backups/`, `ide/`, `shell-snapshots/`, `session-env/`, settings, or credentials.

On import, packages are written back to `%USERPROFILE%\.claude\projects\<project>\<uuid>.jsonl` using the **stored** project directory name. That name is never reconstructed from the `cwd`: Claude collapses both `:` and `\` to `-`, so `c:\Repos\Reborn` and `c-\Repos\Reborn` would produce the same directory and a reconstruction could write into the wrong project.

Claude publishes no active-session file. A session is treated as live — and deferred to a later run rather than failing the run — when a `claude` process is running **and** its transcript was written within the last 30 seconds. Expect your own open session to stay unsynchronized until it goes quiet or the process exits.

### A session that changes working directory

Change directory during a session and Claude copies its transcript into the project folder for the new directory and continues it there. The copy left in the old folder stops at the moment of the move, so one session id exists as two files whose contents differ.

Both the sync scan and the session viewer keep the copy with the most recent write and ignore the rest; a write-time tie is broken on the longer transcript, then on path, so every machine chooses the same file. The frozen copy is an earlier state of the same conversation, so nothing is lost by ignoring it — and it is left on disk untouched.

The live copy is chosen before the liveness rule above is applied. A session still being written is therefore deferred as a whole rather than having its frozen copy published in its place.

### Upgrade every machine before the first Claude push

`ObjectKind` is stored in the encrypted index as an integer, and an older `agent-sync` rejects the **entire** index when it meets a value it does not know:

```
Repository index contains an invalid object kind.
```

That breaks `pull` on the old machine completely, not just for Claude objects. **Upgrade every machine that shares the repository before the first push that carries a Claude session.** Checking is cheap: `agent-sync status` prints `claude-sessions=` on an upgraded build and does not on an older one.

### Claude memory files

When a project has a `memory/` directory, each `*.md` file in it — including the `MEMORY.md` index — is synchronized as its own object under logical id `cm-<hex(project)>.<name>`. The traveling bytes are the markdown itself after newline normalization; the project segment lives in the id because it cannot be recovered from the body. There is no size limiter: these files are small, and a truncation that is not a fixed point is how imported sessions were left in permanent conflict.

Memory files are not session history. They do not appear in `--manage` or `--sessions`. A machine without a Claude home defers them the same way it defers Claude sessions, and never publishes a tombstone for a kind it did not scan.

### Upgrade every machine before the first Claude memory push

`ObjectKind.ClaudeMemory` is a new integer in the encrypted index, and the rule from [the Claude gate](#upgrade-every-machine-before-the-first-claude-push) applies unchanged: a build that does not know the value rejects the **whole** index and its `pull` stops working for every agent, not just for memory files. Upgrade every machine sharing the repository before the first push that carries one. `agent-sync status` prints `claude-memory=` on a build that knows the kind and does not on an older one.

## Continue sessions

When `%USERPROFILE%\.continue\sessions` exists, `agent-sync` also inventories Continue (the VS Code extension) sessions. Set `CONTINUE_GLOBAL_DIR` to point at a different Continue home, the same way `CLAUDE_CONFIG_DIR`, `GROK_HOME`, and `CODEX_HOME` work.

A Continue session is the one agent whose session is not self-contained on disk. The conversation lives in `sessions\<uuid>.json`, but the shared `sessions\sessions.json` decides whether Continue can see it: restore only the file and the session is invisible, restore only the entry and opening it throws. So one encrypted object under logical id `co-<uuid>` carries both.

Nothing else in `~/.continue` is read or synchronized — not `config.yaml` or `config.ts`, which are assistant configuration and can hold API keys, and not `dev_data/`, `index/`, `types/`, or `package.json`.

### Upgrade every machine before the first Continue push

`ObjectKind.ContinueSession` is a new integer in the encrypted index, and the rule from [the Claude gate](#upgrade-every-machine-before-the-first-claude-push) applies unchanged: a build that does not know the value rejects the **whole** index and its `pull` stops working for every agent, not just Continue. Upgrade every machine sharing the repository before the first push that carries a Continue session. `agent-sync status` prints `continue-sessions=` on a build that knows the kind and does not on an older one.

### Upgrade every machine before the first annotation push

`ObjectKind.SessionAnnotations` is a new integer in the encrypted index, and the rule from [the Claude gate](#upgrade-every-machine-before-the-first-claude-push) applies unchanged: a build that does not know the value rejects the **whole** index and its `pull` stops working for every agent, not just for titles. Upgrade every machine sharing the repository before the first push that carries an annotation. `agent-sync status` prints an `annotations=` line on a build that knows the kind and does not on an older one.

An annotation is the first synchronized object that is not session history. It is encrypted like every other object, it is addressed by the agent and session it names, and it is written only into `%LOCALAPPDATA%\CodexHistorySync\annotations` - never into an agent home. Deleting the annotation of a session publishes a tombstone the way deleting a session does, so a title removed on one machine is removed on the others.

Two machines that name the same session between synchronizations conflict on that annotation, exactly as two machines editing one session do, and it is resolved the same way with `--keep-local` or `--keep-remote`. Nothing is merged automatically: the repository index carries hashes, not timestamps, so there is no honest way to tell which title is the newer one without opening both.

### The shared index is merged, never replaced

An import updates the entry for the session it is importing and appends it when it is missing. Every other entry is left exactly as it was, which matters more than it sounds: on a machine that has just joined, most of them describe sessions this repository has never seen.

The entry for the imported session is replaced outright rather than merged field by field. Keeping fields the incoming entry does not carry would make two machines rebuild different objects for one session, and each would then see the other's copy as changed — one session republished back and forth forever.

An index that does not parse as a JSON array stops the import. Continue itself refuses to create a session at all when this file is malformed, so replacing it would turn one broken file into a lost list of every local session. The index is backed up before it is written and replaced atomically, and formatting matches what the extension writes — two-space indentation, LF, no escaping of non-ASCII — so an import that changes nothing leaves the bytes alone.

Deleting a Continue session in `--manage` or `--sessions` removes its entry too. A row pointing at a file that is gone is a row Continue throws on when it is opened.

### Liveness without a process

Continue runs inside the VS Code extension host, so there is no `continue` process to probe the way Claude's is. The only candidate signal, `Code.exe`, is running whenever the editor is open and would defer everything forever.

A Continue session is therefore deferred on write recency alone: written within the last 30 seconds, it waits for a later run. The two-observation stability read still rejects a file that changes while it is being scanned, which is what actually prevents publishing a half-written session. For the same reason the manager never marks a Continue session as active; a session being typed into is caught by the change check instead, immediately before any copy or delete.

### Cross-agent copy

`workspaceDirectory` is a file URI with the drive colon percent-encoded (`file:///c%3A/Repos/Reborn`). Copying out of Continue decodes it to a real path, so a session copied into Claude lands in the project directory the conversation came from. Copying into Continue writes the URI back in the same shape, and a conversation with no working directory gets an empty string rather than a missing field.

Continue's two roles are shaped differently in its own files — a user message holds an array of content parts, an assistant message a plain string — and a copy into Continue writes each the way the extension expects. `thinking` entries, empty assistant placeholders, `contextItems`, `editorState`, and `promptLogs` are dropped: the portable model is text turns only.

## Kimi Code CLI sessions

When `%USERPROFILE%\.kimi-code\sessions` exists, `agent-sync` also inventories Kimi Code CLI sessions. Set `KIMI_CODE_HOME` to point at a different Kimi home, the same way `CONTINUE_GLOBAL_DIR`, `CLAUDE_CONFIG_DIR`, `GROK_HOME`, and `CODEX_HOME` work.

One session lives in `sessions\<workDirKey>\session_<uuid>\` and is synchronized as one encrypted package under logical id `ki-<uuid>` containing `state.json`, every `agents\<id>\wire.jsonl`, and the agent's plan files, together with the session's line in the shared `session_index.jsonl` at the Kimi home root. The index line is merged like Continue's: only the imported session's entry is replaced, every other line is preserved, and an index that does not parse stops the import instead of being replaced.

`state.json` is normalized before packaging: the absolute `agents.*.homedir` paths are replaced with a placeholder and substituted back with this machine's session directory at import. Without that, the same session would hash differently on every machine and republish forever. Nothing outside the session package is read or synchronized — not `logs/`, `notify/`, `tasks/`, `cron/`, `upcoming-goals.json`, or `credentials/`.

Kimi publishes no active-session file. Like Claude, a session is treated as live — and deferred to a later run — when a `kimi`/`kimi-code` process is running **and** its `wire.jsonl` or `state.json` was written within the last 30 seconds.

### Upgrade every machine before the first Kimi push

`ObjectKind.KimiSession` is a new integer in the encrypted index, and the rule from [the Claude gate](#upgrade-every-machine-before-the-first-claude-push) applies unchanged: a build that does not know the value rejects the **whole** index and its `pull` stops working for every agent, not just Kimi. Upgrade every machine sharing the repository before the first push that carries a Kimi session. `agent-sync status` prints `kimi-sessions=` on a build that knows the kind and does not on an older one.

### Cross-agent copy

Copying out of Kimi takes user/assistant text from the `agent.message.appended` events of each agent wire; thinking blocks and tool calls stay behind, the same rule other agents follow. Copying into Kimi synthesizes a new session: a fresh UUID, a `state.json`, a minimal `wire.jsonl`, and a merged index line. The synthesized session is written to look like a native one, but **resuming it inside Kimi Code CLI is not verified** — treat copies into Kimi as archived transcripts rather than continuable conversations.

## Hermes Agent sessions

When a Hermes home exists, `agent-sync` inventories sessions from `state.db`. Resolution order is `HERMES_HOME`, then `%LOCALAPPDATA%\hermes` when that directory exists, then `%USERPROFILE%\.hermes` when that is the tree that holds `state.db` (or the only home present). Named profiles are separate databases at `<home>\profiles\<name>\state.db`.

One session is one encrypted package under logical id `he-<profile>~<session-id>` (`profile` is `default` for the home database). The package is the `sessions` row plus its `messages` rows. SQLite's local message row id is not part of the package, so the same conversation hashes the same way on another machine. Null columns are omitted, so a column only one machine has does not republish forever. Full-text tables, gateway locks, `config.yaml`, credentials, logs, and the WAL are not read.

Import writes those rows back into the local `state.db`, creating the database with the columns the package carries when Hermes has not opened that home yet. A home directory with no `state.db` is not treated as "every Hermes session was deleted": absence is uncertain until a database can be read, so a fresh install cannot publish tombstones for sessions that live on another machine.

Hermes publishes no per-session lock. A session is deferred when a `hermes` process is running **and** its newest message timestamp falls within the last 30 seconds. A session whose rows change between the two scan reads is deferred even when the process name is not visible.

### Upgrade every machine before the first Hermes push

`ObjectKind.HermesSession` is a new integer in the encrypted index, and the rule from [the Claude gate](#upgrade-every-machine-before-the-first-claude-push) applies unchanged: a build that does not know the value rejects the **whole** index and its `pull` stops working for every agent, not just Hermes. Upgrade every machine sharing the repository before the first push that carries a Hermes session. `agent-sync status` prints `hermes-sessions=` on a build that knows the kind and does not on an older one.

### Cross-agent copy

Copying out of Hermes keeps user and assistant text. Tool rows and reasoning stay in the native package and out of the portable copy. Copying into Hermes inserts a new `source=cli` session in the chosen home's default-profile `state.db`, with `active=1` on each message, so `hermes --resume <id>` in that home loads the same turns. Each Hermes home is its own destination: `Hermes (Windows)` and `Hermes (WSL)`, plus the distro name when two WSL homes would otherwise look the same. A session is not offered back into the home it already lives in. Titles are unique in Hermes; a colliding title is retried once with a ` (copy)` suffix.

## Harness settings and authentication snapshots

Regular `sync`, `pull`, and `push` deliberately never read harness settings or authentication files. To back up and restore full harness setups (configs, hooks, plugins, skills, rules, MCP configs, auth tokens, and Windows Credential Manager entries) inside the same encrypted store, use the explicit `harness` commands (compatible with `--profile` / `--select-profile`):

```powershell
agent-sync harness backup [--name <label>] [--only <h1,h2>] [--no-auth]
agent-sync harness list
agent-sync harness inspect [<snapshot-id|latest>]
agent-sync harness restore [<snapshot-id|latest>] [--only <h1,h2>] [--no-auth] [--dry-run]
agent-sync harness delete <snapshot-id>
```

Supported harness keys: `agy`, `hermes`, `claude`, `codex`, `grok`, `kimi`, `mimo`, `kilo`, `opencode`, `continue`, `agent-sound`, `terminalv`.

- **What is captured:** allowlisted config files, hooks, plugins, skills, rules, scripts, MCP configs, auth files (`.env`, `auth.json`, `.credentials.json`, `credentials/`, cookies), and the generic Windows Credential Manager entry `gemini:antigravity` for `agy`. Caches, logs, SQLite databases, locks, `node_modules`, `__pycache__`, binaries, and files larger than 2 MiB are excluded (total snapshot cap: 32 MiB).
- **Cross-machine path normalization:** UTF-8 text configs/scripts normalize machine-specific home paths (`C:\Users\<user>`, JSON-escaped `C:\\Users\\<user>`, `C:/Users/<user>`, `/mnt/c/Users/<user>`, and `/home/<wsl_user>`) to portable tokens at backup time and expand them to the target machine's paths at restore time. Binary files are preserved verbatim.
- **Safe restore & rollback:** `restore --dry-run` previews every change without writing. On a real restore, unchanged files are skipped, every file about to be overwritten is first copied to `%LOCALAPPDATA%\CodexHistorySync\harness-rollback\<timestamp>\`, and SHA-256 + target-root containment checks run before any write.
- **Isolation from session sync:** `SyncEngine` treats `ObjectKind.HarnessSnapshot` (`15`) as explicit-only — regular `sync`/`pull`/`push` and the Web UI never download, overwrite, or delete harness snapshots.
- **Upgrade gate:** `ObjectKind.HarnessSnapshot` (`15`) is a new integer in the encrypted repository index. **Upgrade every machine sharing the repository to `v0.24.0+` before running the first `agent-sync harness backup`.**

## Status and diagnostics

```powershell
agent-sync status
agent-sync doctor
agent-sync doctor --compatibility-session <inactive archived JSONL> --codex-exe <codex executable>
```

`status` also prints a line per installed agent family: Claude (`claude-home=`, `claude-sessions=`, `claude-memory=`, `claude-uncertain=`), Continue, Muse, Kimi, and Hermes (`hermes-home=`, `hermes-sessions=`, `hermes-uncertain=`). `doctor` reports `claude-paths`, `continue-paths`, `kimi-paths`, `muse-paths`, and `hermes-paths`, each of which fails only when no home of that agent was found — that is the first thing to check when the manager shows no panel for that agent.

`status` performs the same authenticated, non-mutating three-way planning used by synchronization. It reports local, remote, pending, and conflict counts plus both the current authenticated remote revision and the last successfully synchronized revision. Its conflict count is the exact identity-deduplicated union of persisted evidence and conflicts in the current plan; an unreadable evidence store makes status fail closed. Equal counts do not hide divergent objects.

`doctor` reports PASS or FAIL for these checks without printing paths, child-process output, URLs, credentials, keys, prompts, or exception text:

- Codex paths and version
- Git version
- GitHub private visibility
- DPAPI key access
- repository schema/index authentication
- Codex process detection
- free disk space
- background-agent installation

Before setup, the repository/key checks are expected to fail. Before agent installation, the agent check is also expected to fail.

The optional `doctor --compatibility-session` form is the documented Codex JSONL reindex gate. It requires both `--compatibility-session` and `--codex-exe`, runs only the disposable-profile compatibility probe, never prints the session path or executable path, and returns exit code `0` on PASS or `3` on FAIL. See `docs/compatibility.md` for recorded results.

Set `CODEX_EXE` to force a specific Codex binary for process detection and the join-time compatibility probe. When unset, the CLI resolves the first-party Windows IDE extension install (`openai.chatgpt-*-win32-x64\bin\windows-x86_64\codex.exe`) under:

- `%USERPROFILE%\.vscode\extensions` (VS Code)
- `%USERPROFILE%\.vscode-oss\extensions` (**VSCodium**)
- `%USERPROFILE%\.vscode-insiders\extensions`
- `%USERPROFILE%\.cursor\extensions` / `.cursor-insiders`
- `%USERPROFILE%\.windsurf\extensions`

then `codex.exe` on `PATH`. VSCodium does not use the Microsoft Marketplace by default: install Codex via Open VSX if available, or **Extensions: Install from VSIX…** (official `openai.chatgpt` VSIX).

If Codex is not installed, `join` prints a warning and continues so Grok sessions and on-disk Codex JSONL can still be imported. When Codex *is* present but the disposable reindex probe fails, `join` hard-fails with `Gate failed: codex-compatibility` and a `diagnostic:` line. Install the OpenAI Codex IDE extension (VS Code / Cursor / Windsurf) or put `codex.exe` on `PATH` / set `CODEX_EXE` so reindex can be verified. Use `doctor --compatibility-session <jsonl> --codex-exe <path>` to re-test the probe alone.

### A gate that failed on the first join

`Gate failed: private-visibility.` now comes with the `diagnostic:` line that says which of the two
causes it was. An unauthenticated `gh` and a repository that is genuinely public fail the same gate,
and the fix differs:

```powershell
gh auth status   # 401 here means the first cause
gh auth login
```

### A machine that never joined

Every command except `init`, `join`, `update`, and `titles` needs a local configuration, and a
machine that never ran `join` has none. That is a step not taken rather than a failure, and it says
so:

```
This machine is not joined to a repository yet.
Run: agent-sync join <remote-url>
```

No failure report is written for it. Note that the configuration lives under the Windows account
that ran `join`: signing in as a different user on the same machine is a machine that never joined.

### When a command only prints an exception type

`Operation failed: <Type>.` is deliberately all the console says: the message of an exception can
carry a path, a remote URL, or the text of a prompt, and a console is the thing people paste into
a chat. The detail is written instead to a file on the machine that failed, and the command prints
where:

```
%LOCALAPPDATA%CodexHistorySynclogslast-failure.log
```

It holds the version, the commit, the time, and the full exception chain with its stack, and it is
overwritten by the next failure. Read it there rather than re-running with more switches; there are
none. It is written best-effort, so a failure that is itself about the disk may leave none behind.

## Updating

```powershell
agent-sync --version
agent-sync update --check
agent-sync update
agent-sync update --version 0.7.0
```

`update` replaces the running `agent-sync.exe` with a release published in `XYphrodite/agent-history-sync`. The source repository is fixed in code: there is no option, environment variable, or configuration entry that points the command at another origin.

Without `--version` the command installs the latest release and does nothing when that release is not newer than the installed build, including when "latest" moves backwards. A pinned `--version` is an instruction rather than a comparison: it installs that tag even when it is the same version or older, which is how a bad release is undone. A tag that is not `vX.Y.Z` is refused rather than ordered by guesswork.

Every applied update passes three refusals before anything is replaced: the download must match the release's `agent-sync.exe.sha256` asset, it must be a Windows executable, and it must answer `--help` within 30 seconds while still in its staging directory. `--help` is the probe because every published release answers it, so pinning an older tag still works. Any of the three failing leaves the installed binary untouched.

The same probe runs once more against the installed path after the swap, and a failure there restores the previous binary. It runs in that order for a concrete reason: the release binary is a single-file bundle that loads its own assemblies back out of its own file, so once the running executable has renamed itself away it can no longer load anything it has not already touched. The staging run is what makes the second run possible at all.

Windows cannot overwrite a running image, so the previous binary is renamed to `agent-sync.exe.old-<timestamp>` beside the new one. That file stays mapped by the process that performed the update, so it is deleted by a later `agent-sync update` run rather than by the one that created it.

`update` constructs no Git, GitHub, or Codex services, so it still works on a machine whose sync configuration is broken. It does not touch the background agent task: the install path does not change, and the `AgentHistorySync` task keeps pointing at the updated binary. Close `--manage` and `--sessions` first — another running agent-sync holds the same file.

The command replaces an installed `agent-sync.exe` only. Started any other way, including through `dotnet run`, it declines rather than replacing whatever is hosting it. A build older than 0.8.0 has no `update` command at all: install once with `scripts/install.ps1`, then use `agent-sync update` from then on.

## Background agent

Install or remove the current executable's per-user logon task:

```powershell
agent-sync agent install
agent-sync agent uninstall
```

The task is named `AgentHistorySync`, runs only for the current Windows user at logon, and has one exact action: the canonical absolute path of the installing executable with arguments `agent run`. Installation and removal query Task Scheduler XML through the Task Scheduler API rather than localized command output. They refuse to replace or remove a same-name task whose executable, arguments, user, or logon trigger does not match.

At logon the agent performs a bidirectional sync if Codex is stopped. While Codex is active it runs push-only synchronization and an authenticated read-only preview; it never requests an import or conflict resolution. When every relevant Codex process exits, the agent continues checking process state through a two-second quiet window before bidirectional synchronization. A process restart resets that window. Failures retry after 30 seconds with exponential backoff capped at 30 minutes, and Ctrl+C is a normal shutdown when `agent run` is launched interactively.

Set `CODEX_EXE` to the absolute Codex executable path when a specific installation must be matched. With a configured path, only that executable and known first-party names under trusted roots (including the VS Code extension layout) count as Codex; a same custom name alone at an arbitrary path is ignored. Known names `codex`, `Codex`, and `ChatGPT` at an unrecognized readable path fail closed as active so imports are postponed rather than racing an unknown Codex channel. Access-denied process/path inspection is also treated as active.

Notifications report only pending-restart counts, unresolved-conflict counts, repeated-failure counts, and recovery. Structured JSON-line logs live under `%LOCALAPPDATA%\CodexHistorySync\logs`, rotate at 10 MiB, and retain at most five files. They contain operation IDs, modes, object counts, elapsed milliseconds, sanitized revision tokens, and fixed error codes. Exception messages, paths, URLs, credentials, keys, and history plaintext are not accepted by the logging surface.

## Conflicts

List unresolved conflicts:

```powershell
agent-sync conflicts
```

The listing contains only conflict IDs, hashes, device IDs, and UTC timestamps. It never displays decrypted history.

Choose exactly one resolution action:

```powershell
agent-sync resolve CONFLICT_ID --keep-local
agent-sync resolve CONFLICT_ID --keep-remote
agent-sync resolve CONFLICT_ID --export-both C:\existing-parent\new-export-directory
```

`--export-both` decrypts both retained envelopes into a newly created directory. The destination must be absolute, must not already exist, must have an existing parent, must be outside Codex history and conflict storage, and must pass the existing reparse-point/path-boundary checks. Export does not resolve the conflict, retains its encrypted evidence, and returns exit code 4 while any conflict remains.

The keep actions authenticate the stored evidence and current remote snapshot while holding the repository lock. Each side retains its own authenticated object kind, so resolving a same-ID active/archived conflict moves the chosen version to the correct history area. The chosen side is published with compare-and-swap before any local mutation, then applied through the guarded history writer and recorded as the new baseline.

After remote, local, and state work all succeed, live evidence is retired by an atomic same-parent rename. A rename failure leaves it live and makes the resolution fail for an idempotent retry. Cleanup after a successful rename is best effort: retired artifacts are excluded from conflict listings and are safely retried on a later listing or process restart. No plaintext is printed.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | Command completed successfully |
| 1 | Operational failure, such as unavailable Git/GitHub or local I/O failure |
| 2 | Invalid command or option usage |
| 3 | Security or compatibility gate failure |
| 4 | One or more conflicts remain unresolved |

Diagnostics deliberately use stable summaries. Raw exception messages and external command output are not copied to CLI output because they may contain credential-bearing URLs, prompt plaintext, or other sensitive material.

## Backup recovery drill

Backups live outside Codex history under `%LOCALAPPDATA%\CodexHistorySync\repositories\REPOSITORY_ID\backups`. Each record contains `content.bin` and `manifest.json`; the manifest records the absolute original path and SHA-256 content hash. Normal synchronization verifies backup bytes before every restore. There is no backup-restore CLI command in the MVP, so manual disaster recovery is deliberately offline and explicit.

Close Codex, remove only this executable's background task, and select the intended backup record:

```powershell
agent-sync agent uninstall
$record = 'C:\Users\USER\AppData\Local\CodexHistorySync\repositories\REPOSITORY_ID\backups\BACKUP_ID'
$manifest = Get-Content (Join-Path $record 'manifest.json') -Raw | ConvertFrom-Json
$content = Join-Path $record 'content.bin'
$actual = (Get-FileHash $content -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $manifest.contentHash.hex.ToLowerInvariant()) { throw 'Backup hash verification failed.' }
```

Before replacing anything, copy the current target to a separate recovery directory. Restore through a sibling temporary file on the same volume, then replace the destination:

```powershell
$target = [IO.Path]::GetFullPath($manifest.originalPath)
$safety = "$target.before-manual-restore"
Copy-Item -LiteralPath $target -Destination $safety
$temporary = "$target.restore-$([guid]::NewGuid().ToString('N')).tmp"
Copy-Item -LiteralPath $content -Destination $temporary
if ((Get-FileHash $temporary -Algorithm SHA256).Hash.ToLowerInvariant() -ne $actual) { throw 'Staged restore verification failed.' }
[IO.File]::Replace($temporary, $target, $null)
```

Start Codex and confirm the restored chat is visible, close Codex, run `agent-sync doctor` and `agent-sync sync`, then reinstall the agent with `agent-sync agent install`. Keep the safety copy until the next successful two-device convergence check. If the target does not exist, use `Move-Item -LiteralPath $temporary -Destination $target` instead of `File.Replace`.

For conflict recovery, export both retained versions before choosing a side:

```powershell
agent-sync conflicts
agent-sync resolve CONFLICT_ID --export-both C:\Recovery\new-export-directory
Get-FileHash C:\Recovery\new-export-directory\*.jsonl -Algorithm SHA256
agent-sync resolve CONFLICT_ID --keep-local   # or --keep-remote
agent-sync sync
```

`--export-both` leaves the conflict unresolved. Same-chat concurrent editing is unsupported: the utility preserves both whole-file versions and never attempts a line or JSON merge.
