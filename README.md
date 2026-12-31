# Agent History Sync

Windows 11 x64 CLI that synchronizes **Codex**, **Grok CLI**, **Claude Code**, **Continue**, **Kimi Code CLI**, and **Hermes Agent** conversation history through encrypted storage: a private GitHub repository or a self-hosted PostgreSQL API over Tailscale.

CLI для Windows 11 x64: синхронизация истории **Codex**, **Grok CLI**, **Claude Code**, **Continue**, **Kimi Code CLI** и **Hermes Agent** через зашифрованное хранилище — private-репозиторий GitHub или свой сервер с PostgreSQL через Tailscale.

Self-hosted backend / серверное хранилище (slice 3): [setup, trust boundary, backup and restore](docs/server.md). No API token; client-side encryption remains. Existing GitHub installations are not migrated automatically.

Per-command profiles / Профиль для каждой команды: `agent-sync sync --profile xeon`,
`agent-sync --sessions --profile reader`, or `--select-profile` for an interactive choice.
[Register connections and separate session copies / Настройка профилей](docs/profiles.md).

---

## English

> **Upgrading with more than one machine:** update **every** machine before the first `push` that carries a Claude memory file. `ObjectKind.ClaudeMemory` is new in the encrypted index and an older build rejects the whole index when it meets it. See [operations](docs/operations.md#upgrade-every-machine-before-the-first-claude-memory-push).

> **Upgrading from 0.5.x with more than one machine:** update **every** machine before the first `push` that carries a Claude Code session. An older build rejects the whole encrypted index when it meets the new object kind, which breaks `pull` there entirely — not just for Claude. See [operations](docs/operations.md#upgrade-every-machine-before-the-first-claude-push).

> **Upgrading with more than one machine (Kimi):** update **every** machine before the first `push` that carries a Kimi Code CLI session. `ObjectKind.KimiSession` is new in the encrypted index and an older build rejects the whole index when it meets it. See [operations](docs/operations.md#upgrade-every-machine-before-the-first-kimi-push).

> **Upgrading with more than one machine (Hermes):** update **every** machine before the first `push` that carries a Hermes Agent session. `ObjectKind.HermesSession` is a new integer in the encrypted index and an older build rejects the whole index when it meets it. See [operations](docs/operations.md#upgrade-every-machine-before-the-first-hermes-push).

> **Upgrading with more than one machine (Harness snapshots, v0.24.0+):** update **every** machine before the first `agent-sync harness backup`. `ObjectKind.HarnessSnapshot` (`15`) is a new integer in the encrypted index and an older build rejects the whole index when it meets it. See [operations](docs/operations.md#harness-settings-and-authentication-snapshots).

### What it syncs

| Agent | Local path | What is uploaded |
|---|---|---|
| **Codex** | `%USERPROFILE%\.codex` | Active/archived session JSONL (size-normalized; no SQLite, auth, logs, or attachments) |
| **Grok CLI** | `%USERPROFILE%\.grok\sessions` | Per-session package: `chat_history` + `summary` (no `terminal/` logs) |
| **Claude Code** | `%USERPROFILE%\.claude\projects` | One transcript JSONL per session, plus each markdown file under `<project>/memory/` as its own object (nothing from `backups/`, `ide/`, `shell-snapshots/`, `session-env/`) |
| **Continue** | `%USERPROFILE%\.continue\sessions` | One session JSON plus its entry in the shared `sessions.json` (nothing from `config.yaml`, `config.ts`, `dev_data/`, `index/`) |
| **Kimi Code CLI** | `%USERPROFILE%\.kimi-code\sessions` | Per-session package: `state.json` plus every `agents/<id>/wire.jsonl` and plan file, plus its line in the shared `session_index.jsonl` (nothing from `logs/`, `notify/`, `tasks/`, `cron/`, `credentials/`) |
| **Hermes Agent** | every home on the machine: `%LOCALAPPDATA%\hermes`, `%USERPROFILE%\.hermes` when that tree holds `state.db`, plus `<user>\.hermes` in each **running WSL distribution** (`\\wsl.localhost\<distro>\...`) | One session from `state.db`: the `sessions` row and its `messages`. Nothing from `config.yaml`, credentials, logs, the WAL, or the full-text index. Named profiles under `profiles/<name>/state.db` are included. The same session id in two homes counts once (the first home wins). Set `HERMES_HOME` to scan exactly one home, or `AGENT_SYNC_HERMES_WSL=0` to skip WSL; imports land in the first home |

Writing or deleting Hermes sessions in WSL requires `/usr/bin/python3` with `sqlite3` in the selected distribution. The operation runs in a Linux SQLite transaction. If the helper cannot run, agent-sync does not replace the database files.

Beside the sessions themselves, `agent-sync` synchronizes the **titles and descriptions you give them** in `--sessions`: one small encrypted object per named session, kept in `%LOCALAPPDATA%\CodexHistorySync\annotations` and never written into an agent home.

With the Git backend, each successful publish rewrites `main` to a **single orphan commit** (snapshot store, not append-only history). The server backend atomically publishes an encrypted snapshot in PostgreSQL. Large tool outputs, compaction snapshots, and images are stripped or truncated before encrypt/upload. Local agent homes on disk are **not** modified by upload normalization.

Session titling is turned on with `agent-sync titles set http://<host>:11434`, checked with `agent-sync titles test`, and turned off with `agent-sync titles off`.

The public command is `agent-sync`, and the release binary is `agent-sync.exe`. The Git backend needs Git and GitHub CLI (`gh`); the server backend needs access to the private API instead. Agent homes are local in both modes.

For compatibility with existing installations, the installer deliberately keeps `agent-sync.exe` under `%LOCALAPPDATA%\Programs\CodexHistorySync`, while application state remains under `%LOCALAPPDATA%\CodexHistorySync`. These are separate directories; upgrading does not migrate or rename either one.

### Repositories

| Repo | Purpose |
|---|---|
| [`XYphrodite/agent-history-sync`](https://github.com/XYphrodite/agent-history-sync) | Source code |
| [`XYphrodite/agent-history-sync-data`](https://github.com/XYphrodite/agent-history-sync-data) | Encrypted history data (**private**) |

### Install

**From GitHub Releases (recommended):**

```powershell
# Latest release → %LOCALAPPDATA%\Programs\CodexHistorySync\agent-sync.exe
# Asks interactively whether to add the install dir to your user PATH.
irm https://raw.githubusercontent.com/XYphrodite/agent-history-sync/main/scripts/install.ps1 | iex
```

```powershell
# Pin a version; force PATH yes/no without prompting
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/XYphrodite/agent-history-sync/main/scripts/install.ps1))) -Version v0.7.0 -AddToPath
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/XYphrodite/agent-history-sync/main/scripts/install.ps1))) -Version v0.7.0 -NoPath
```

**From a local build:**

```powershell
$install = Join-Path $env:LOCALAPPDATA 'Programs\CodexHistorySync'
New-Item -ItemType Directory -Force $install | Out-Null
Copy-Item .\agent-sync.exe (Join-Path $install 'agent-sync.exe')
& (Join-Path $install 'agent-sync.exe') --help
```

**Publish a new release** (maintainers): push an annotated tag `vX.Y.Z` (or run `.\scripts\publish-release.ps1 -Version X.Y.Z`). GitHub Actions builds `win-x64` and attaches `agent-sync.exe` + SHA-256.

### Update

```powershell
agent-sync --version          # what is installed
agent-sync update --check     # what is published
agent-sync update             # install the latest release
agent-sync update --version v0.7.0   # pin a tag, including an older one
```

In a terminal, `update` shows a release-check spinner, then download progress with percentage, transferred bytes, speed and estimated time remaining. Checksum verification and installation have their own status messages. Redirected output prints one line per phase; a download with no known size uses an indeterminate bar.

Before downloading, `update` shows the selected release's notes (up to 600 characters / 12 lines) and a link to the full GitHub release. `update --check` shows the same notes without downloading; already-current checks stay quiet about notes unless you pin a tag. Notes remain in the output after progress finishes, including when output is redirected. This is the selected release's description, not an aggregate changelog of skipped versions.

`update` replaces the running `agent-sync.exe` in place. The download must match the release's SHA-256 asset, be a Windows executable, and answer `--help` before it is installed and again afterwards; any failure leaves the previous binary in place. The source repository is fixed in code and cannot be redirected. Close `--manage` and `--sessions` first, and note that a build older than 0.8.0 has no `update` command — install it once with `scripts/install.ps1`. See [operations](docs/operations.md#updating).

### Initialize and join

On the first PC (empty private data repo):

```powershell
agent-sync init https://github.com/OWNER/agent-history-sync-data.git
agent-sync push
```

On another PC:

```powershell
agent-sync join https://github.com/OWNER/agent-history-sync-data.git
agent-sync join https://github.com/OWNER/agent-history-sync-data.git --apply
agent-sync sync
```

Passphrases are prompted interactively and must **never** be put on the command line.

### Everyday commands

```powershell
agent-sync status
agent-sync doctor
agent-sync push    # upload only
agent-sync pull    # download only
agent-sync sync    # bidirectional
agent-sync agent install
agent-sync agent uninstall
agent-sync update
agent-sync conflicts
agent-sync resolve CONFLICT_ID --keep-local    # or --keep-remote
agent-sync resolve CONFLICT_ID --export-both C:\Recovery\new-directory
agent-sync search <query>
agent-sync harness backup [--name <label>] [--only <h1,h2>] [--no-auth]
agent-sync harness list
agent-sync harness restore [<snapshot-id|latest>] [--only <h1,h2>] [--no-auth] [--dry-run]
```

If an active Codex or Grok process locks a session after scanning, `push`/`sync` publishes the remaining sessions and safely retries the locked session on a later run.

Manual `sync`, `push`, and `pull` print elapsed phase updates while they run. Codex/Grok and per-session reads are bounded-parallel; unchanged repositories authenticate the encrypted index and exact opaque-object set without loading every remote ciphertext body.

### Harness settings & auth backup

```powershell
agent-sync harness backup [--name <label>] [--only <h1,h2>] [--no-auth]
agent-sync harness list
agent-sync harness inspect [<snapshot-id|latest>]
agent-sync harness restore [<snapshot-id|latest>] [--only <h1,h2>] [--no-auth] [--dry-run]
agent-sync harness delete <snapshot-id>
```

Explicitly saves and restores encrypted snapshots (`ObjectKind.HarnessSnapshot = 15`) of configs, hooks, plugins, skills, rules, MCP configs, auth files (`.env`, `auth.json`, `.credentials.json`, `credentials/`), and the Windows Credential Manager entry for Antigravity (`gemini:antigravity`) across **agy**, **hermes** (WSL + Windows), **claude**, **codex**, **grok**, **kimi**, **mimo**, **kilo**, **opencode**, **continue**, **agent-sound**, and **terminalv**. Home paths are normalized for cross-user restores, existing files are backed up under `%LOCALAPPDATA%\CodexHistorySync\harness-rollback\` before overwrite, and regular `sync`/`pull`/`push` never touches or deletes harness snapshots. See [operations](docs/operations.md#harness-settings-and-authentication-snapshots) and [security](docs/security.md#harness-snapshots-boundary).

### Local MCP server

`agent-sync mcp` lets an MCP client search local sessions with `search_sessions` and read paged user/assistant text with `get_session`. It uses stdio and the same local SQLite catalog as `search`; no GitHub connection or joined repository is needed. See [MCP setup and tool arguments](docs/mcp.md).

### Local session manager

```powershell
agent-sync --manage
```

This opens a session manager with one panel per installed agent (Codex, Grok, Claude, Continue, Kimi) for local copy and local deletion. Panels wrap onto a second band when the terminal is too narrow for all of them side by side. It does not contact GitHub, Git, or the configured sync repository, and it does not change sync state. See [operations](docs/operations.md#local-cross-agent-session-manager) for the safety rules and controls.

### Session viewer

```powershell
agent-sync --sessions
```

Opens a desktop window with local conversations on the left and the selected transcript on the right. For a Codex chat, **Show subagents** reveals its nested workers. Messages, tool calls and results are searchable; search hits navigate to the owning conversation. Export one transcript or a whole chat family as Markdown with an index. The Avalonia UI is designed for Windows, Linux and macOS; Windows is the currently validated desktop platform. The old TUI source is retained without a public launcher. See [operations](docs/operations.md#session-viewer).

```powershell
agent-sync search xylophone handshake
```

Same corpus search from the command line: portable user/assistant text in `%LOCALAPPDATA%\CodexHistorySync\catalog.db` (SQLite FTS5). It does not contact GitHub or the sync repository.

### Docs

- [operations](docs/operations.md)
- [security](docs/security.md)
- [compatibility](docs/compatibility.md)

### Uninstall

```powershell
agent-sync agent uninstall
# then delete the executable
```

Deleting `%LOCALAPPDATA%\CodexHistorySync` removes keys, config, conflict evidence, and backups — do this only after all devices are verified.

---

## Русский

### Что синхронизируется

| Агент | Локальный путь | Что уходит в cloud |
|---|---|---|
| **Codex** | `%USERPROFILE%\.codex` | JSONL активных/архивных сессий (сжатый вид; без SQLite, auth, логов, вложений) |
| **Grok CLI** | `%USERPROFILE%\.grok\sessions` | Пакет на сессию: `chat_history` + `summary` (без логов `terminal/`) |
| **Claude Code** | `%USERPROFILE%\.claude\projects` | По одному JSONL-транскрипту на сессию, плюс каждый markdown-файл из `<project>/memory/` отдельным объектом (ничего из `backups/`, `ide/`, `shell-snapshots/`, `session-env/`) |
| **Continue** | `%USERPROFILE%\.continue\sessions` | JSON сессии плюс её запись в общем `sessions.json` (ничего из `config.yaml`, `config.ts`, `dev_data/`, `index/`) |
| **Kimi Code CLI** | `%USERPROFILE%\.kimi-code\sessions` | Пакет на сессию: `state.json` плюс все `agents/<id>/wire.jsonl` и файлы планов, плюс её строка в общем `session_index.jsonl` (ничего из `logs/`, `notify/`, `tasks/`, `cron/`, `credentials/`) |
| **Hermes Agent** | все дома Hermes на машине: `%LOCALAPPDATA%\hermes`, `%USERPROFILE%\.hermes` (если там лежит `state.db`), плюс `<user>\.hermes` в каждом **запущенном дистрибутиве WSL** (`\\wsl.localhost\<distro>\...`) | Одна сессия из `state.db`: строка `sessions` и её `messages`. Ничего из `config.yaml`, ключей, логов, WAL и полнотекстового индекса. Именованные профили `profiles/<name>/state.db` тоже входят. Одинаковый id сессии в двух домах считается одной сессией (выигрывает первый дом). `HERMES_HOME` ограничивает поиск одним домом, `AGENT_SYNC_HERMES_WSL=0` отключает обход WSL; импорты кладутся в первый дом |

Для записи и удаления сессий Hermes в WSL нужен `/usr/bin/python3` с модулем `sqlite3` в выбранном дистрибутиве. Операция выполняется в транзакции SQLite внутри Linux. Если запустить Python не удалось, agent-sync не подменяет файлы базы.

Каждый успешный publish переписывает `main` в **один orphan-коммит** (хранилище-snapshot, не append-only история). Крупные tool-output’ы, compaction и картинки отбрасываются или обрезаются перед шифрованием. Локальные каталоги агентов **не меняются**.

Публичная команда называется `agent-sync`, а релизный файл — `agent-sync.exe`. Нужны: Git, GitHub CLI (`gh`) и сами агенты.

Для совместимости с существующими установками `agent-sync.exe` намеренно остаётся в `%LOCALAPPDATA%\Programs\CodexHistorySync`, а данные приложения — в `%LOCALAPPDATA%\CodexHistorySync`. Это разные каталоги; при обновлении ни один из них не переносится и не переименовывается.

### Репозитории

| Репозиторий | Назначение |
|---|---|
| [`XYphrodite/agent-history-sync`](https://github.com/XYphrodite/agent-history-sync) | Исходный код |
| [`XYphrodite/agent-history-sync-data`](https://github.com/XYphrodite/agent-history-sync-data) | Зашифрованные данные (**private**) |

### Установка

**Из GitHub Releases (рекомендуется):**

```powershell
# Последний релиз → %LOCALAPPDATA%\Programs\CodexHistorySync\agent-sync.exe
# Спросит, добавлять ли каталог в user PATH.
irm https://raw.githubusercontent.com/XYphrodite/agent-history-sync/main/scripts/install.ps1 | iex
```

```powershell
# Конкретная версия; PATH без вопроса
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/XYphrodite/agent-history-sync/main/scripts/install.ps1))) -Version v0.7.0 -AddToPath
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/XYphrodite/agent-history-sync/main/scripts/install.ps1))) -Version v0.7.0 -NoPath
```

**Из локальной сборки:**

```powershell
$install = Join-Path $env:LOCALAPPDATA 'Programs\CodexHistorySync'
New-Item -ItemType Directory -Force $install | Out-Null
Copy-Item .\agent-sync.exe (Join-Path $install 'agent-sync.exe')
& (Join-Path $install 'agent-sync.exe') --help
```

**Новый релиз** (для maintainers): тег `vX.Y.Z` или `.\scripts\publish-release.ps1 -Version X.Y.Z` — Actions соберёт `win-x64` и приложит `agent-sync.exe` + SHA-256.

### Обновление

```powershell
agent-sync --version          # что установлено
agent-sync update --check     # что опубликовано
agent-sync update             # поставить последний релиз
agent-sync update --version v0.7.0   # закрепить тег, в том числе более старый
```

В терминале `update` показывает спиннер проверки релиза, затем полосу загрузки с процентами, объёмом, скоростью и оставшимся временем. Проверка контрольной суммы и установка отображаются отдельными этапами. При перенаправлении вывода печатается одна строка на этап; если размер файла неизвестен, полоса загрузки работает без процентов.

Перед загрузкой `update` показывает описание выбранного релиза (до 600 символов / 12 строк) и ссылку на полный релиз GitHub. `update --check` показывает то же описание без загрузки; если обновлений нет, описание не повторяется, кроме случая с явно заданным тегом. Описание остаётся в выводе после завершения прогресса, в том числе при перенаправлении в файл. Это описание выбранного релиза, а не сводка всех пропущенных версий.

`update` заменяет запущенный `agent-sync.exe` на месте. Скачанный файл обязан совпасть с SHA-256 из релиза, быть Windows-исполняемым и ответить на `--help` до установки и ещё раз после; любая осечка оставляет прежний бинарь на месте. Репозиторий-источник зашит в коде и не переопределяется. Сначала закройте `--manage` и `--sessions`; сборка старше 0.8.0 команды `update` не знает — её ставят один раз через `scripts/install.ps1`. Подробности — в [operations](docs/operations.md#updating).

### Init и join

Первый ПК (пустой private data-репо):

```powershell
agent-sync init https://github.com/OWNER/agent-history-sync-data.git
agent-sync push
```

Второй ПК:

```powershell
agent-sync join https://github.com/OWNER/agent-history-sync-data.git
agent-sync join https://github.com/OWNER/agent-history-sync-data.git --apply
agent-sync sync
```

Passphrase вводится интерактивно и **никогда** не передаётся аргументом CLI.

### Обычные команды

```powershell
agent-sync status
agent-sync doctor
agent-sync push    # только отдать
agent-sync pull    # только принять
agent-sync sync    # в обе стороны
agent-sync agent install
agent-sync agent uninstall
agent-sync update
agent-sync conflicts
agent-sync resolve CONFLICT_ID --keep-local    # или --keep-remote
agent-sync resolve CONFLICT_ID --export-both C:\Recovery\new-directory
agent-sync search <query>
agent-sync harness backup [--name <label>] [--only <h1,h2>] [--no-auth]
agent-sync harness list
agent-sync harness restore [<snapshot-id|latest>] [--only <h1,h2>] [--no-auth] [--dry-run]
```

Если активный процесс Codex или Grok блокирует сессию после сканирования, `push`/`sync` публикует остальные и безопасно повторит заблокированную сессию позже.

Ручные `sync`, `push` и `pull` печатают фазы с затраченным временем. Чтение Codex/Grok и тел сессий идёт ограниченным параллелизмом; для неизменённого репозитория проверяются зашифрованный индекс и набор opaque-объектов, без загрузки каждого ciphertext.

### Бэкап и восстановление настроек харнессов

```powershell
agent-sync harness backup [--name <label>] [--only <h1,h2>] [--no-auth]
agent-sync harness list
agent-sync harness inspect [<snapshot-id|latest>]
agent-sync harness restore [<snapshot-id|latest>] [--only <h1,h2>] [--no-auth] [--dry-run]
agent-sync harness delete <snapshot-id>
```

Явно сохраняет и восстанавливает зашифрованный снапшот (`ObjectKind.HarnessSnapshot = 15`) конфигов, хуков, плагинов, скиллов, правил, MCP, файлов авторизации (`.env`, `auth.json`, `.credentials.json`, `credentials/`) и записи Windows Credential Manager для Antigravity (`gemini:antigravity`) по харнессам: **agy**, **hermes** (WSL + Windows), **claude**, **codex**, **grok**, **kimi**, **mimo**, **kilo**, **opencode**, **continue**, **agent-sound**, **terminalv**. Домашние пути автоматически нормализуются для переноса между разными пользователями/машинами, перед перезаписью создаётся локальный rollback в `%LOCALAPPDATA%\CodexHistorySync\harness-rollback\`, а обычный `sync`/`pull`/`push` и Web UI не трогают снапшоты харнессов. Перед первым `harness backup` обновите `agent-sync` на всех машинах до `v0.24.0+`. Подробности — в [operations](docs/operations.md#harness-settings-and-authentication-snapshots) и [security](docs/security.md#harness-snapshots-boundary).

### Локальный MCP-сервер

`agent-sync mcp` даёт MCP-клиенту два инструмента: `search_sessions` для поиска и `get_session` для постраничного чтения текста user/assistant. Сервер работает по stdio и использует тот же SQLite-каталог, что и `search`; подключение к GitHub и инициализация синхронизации не нужны. [Настройка и параметры инструментов](docs/mcp.md).

### Локальный менеджер сессий

```powershell
agent-sync --manage
```

Менеджер сессий с панелью на каждого установленного агента (Codex, Grok, Claude, Continue, Kimi) для локального копирования и удаления. Если терминал узкий, панели переносятся на вторую полосу. Не обращается к GitHub/Git и не меняет состояние синхронизации. Правила и клавиши — в [operations](docs/operations.md#local-cross-agent-session-manager).

### Просмотр сессий

```powershell
agent-sync --sessions
```

Открывает отдельное окно: слева локальные чаты, справа переписка. В выбранном чате Codex переключатель **Show subagents** раскрывает вложенный список субагентов. Поиск охватывает сообщения, вызовы инструментов и результаты; из найденного можно перейти к нужному субагенту. Экспортируется либо один чат, либо вся ветка в папку Markdown-файлов с оглавлением. Интерфейс на Avalonia рассчитан на Windows, Linux и macOS; проверенная сейчас платформа — Windows. Код TUI сохранён без отдельной команды запуска. Подробности — в [operations](docs/operations.md#session-viewer).

```powershell
agent-sync search xylophone handshake
```

Тот же поиск по корпусу из командной строки: portable-текст user/assistant в `%LOCALAPPDATA%\CodexHistorySync\catalog.db` (SQLite FTS5). GitHub и репозиторий синхронизации не трогает.

### Документация

- [operations](docs/operations.md) — эксплуатация  
- [security](docs/security.md) — угрозы и ключи  
- [compatibility](docs/compatibility.md) — gate совместимости Codex  

### Удаление

```powershell
agent-sync agent uninstall
# затем удалить exe
```

Удаление `%LOCALAPPDATA%\CodexHistorySync` стирает ключи, конфиг, конфликты и бэкапы — только после проверки всех устройств.
