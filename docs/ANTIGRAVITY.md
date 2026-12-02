# Antigravity reference notes

How costats reads Google Antigravity quota, and why it works this way.

## Summary

Google has no public quota API for Antigravity. costats reads quota from two local sources,
in order:

1. **The Antigravity app's language server.** While the desktop app or IDE runs, its Go
   language server listens on loopback and answers Connect-JSON requests. Antigravity's own UI
   and other third-party tools read quota the same way. This is instant and sends nothing off
   the machine.
2. **`agy -p /usage --output-format json`.** When no app server can be read, costats runs the
   Antigravity CLI's own `/usage` command. agy fetches quota from Google with its own sign-in,
   so this works with only the CLI installed, for example when T3 Code drives agy. It runs at
   most once every 4 minutes, because each run boots agy's language server (about 3 seconds)
   and writes a log file under `%USERPROFILE%\.gemini\antigravity-cli\log`.

costats never reads, refreshes or sends an OAuth token itself.

When neither source answers, the widget keeps the last reading, labels it
`Antigravity unavailable · last read …`, and counts any bucket whose reset time has passed as
full again.

A running `agy` session cannot be read directly. It hosts its language server inside
`agy.exe`, writes no hub file and takes no `--csrf_token` flag, so its token cannot be
discovered, and every method answers `401 missing CSRF token` (checked with agy 1.5.19 and
1.5.20). `agy acp`, which T3 Code launches, behaves the same way.

## Finding the language server

costats tries two sources in order.

1. **Hub discovery files.** Antigravity 2.x writes
   `%USERPROFILE%\.gemini\<app_data_dir>\daemon\hub_<httpPort>.json`. Known values of
   `<app_data_dir>` are `antigravity`, `antigravity-ide` and `antigravity-acp`, so costats scans
   every subdirectory. Each file looks like:

   ```json
   {"pid":68612,"httpsPort":62203,"httpPort":62200,"lsVersion":"2.36.0","csrfToken":"<uuid>"}
   ```

   Antigravity does not delete these files when it exits, so costats skips a file unless its
   `pid` is alive and still belongs to `agy`, `language_server*` or `antigravity*`. That check
   matters because Windows reuses PIDs. Newer files come first.

2. **Process scan** (fallback). Older IDE builds and standalone `agy` instances may not have a
   live hub file. costats then queries WMI (`Win32_Process`) for `agy.exe` and
   `language_server*.exe` processes whose command line mentions Antigravity, which excludes
   other Codeium-based editors such as Windsurf. It reads each process's listening ports from
   the IPv4 TCP table (`GetExtendedTcpTable`).
   - CSRF token: `--csrf_token`, else the hub file with the same PID, else
     `--extension_server_csrf_token`. A process with no token is never sent a request: it
     would only answer 401, and probing its HTTPS port over HTTP prints a TLS error into
     `agy`'s terminal.
   - Extra ports: `--hub_port` / `--hub-port` and `--extension_server_port`. Both spellings of
     each flag are accepted.

   The process scan is slower than reading files, so it runs only if no hub endpoint answers.

A port does not say which scheme it speaks, so costats tries every port over HTTPS first, then
over HTTP. The HTTPS certificate is self-signed, and costats accepts it only for loopback
addresses.

## The agy CLI fallback

costats looks for `agy.exe` on `PATH`, then in `%LOCALAPPDATA%\Microsoft\WinGet\Links`
(GUI apps can miss user `PATH` changes). Before running it, costats checks that:
- agy has a saved login: a Credential Manager entry named `gemini:antigravity` exists. A
  signed-out agy would start an interactive Google sign-in. costats checks only that the entry
  exists and does not read the token.
- `agy --version` is at least 1.1.11. Older builds could treat `/usage` as a model prompt and
  spend quota. The result is cached until the executable changes.

It then runs `agy -p /usage --output-format json --print-timeout 60s` from an empty temp
directory, with stdin closed and `AGY_CLI_DISABLE_AUTO_UPDATE=true` (agy ignores `1`). The run
is killed with its child processes after 75 seconds. costats accepts the output only when
`status` is `SUCCESS` and `command.name` is `usage`:

```json
{"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
  {"name":"Gemini Models","buckets":[
    {"id":"gemini-weekly","window":"weekly","remaining_fraction":0.0173,"reset_time":"2026-12-06T03:24:02Z"},
    {"id":"gemini-5h","window":"5h","remaining_fraction":1,"reset_time":"2026-12-01T10:55:58Z"}]}]}}}
```

agy handles `/usage` locally only while it reaches agy as exactly that argument and agy still
treats it as a built-in command. Anything else sends the text to the model, which spends quota:
- a shell that rewrites the argument (Git Bash turns `/usage` into `C:/Program Files/Git/usage`);
- `--disable-slash-commands`;
- a skill or custom command named `usage`;
- a future agy build that renames the command.

costats starts `agy.exe` directly with an argument list, so no shell sits in between. If agy
still answers with a model turn (`num_turns` above 0, token `usage`, or a `response` in place
of `command`), costats logs a warning and stops running `/usage` until the agy executable
changes, even across restarts. The block is stored in
`%LOCALAPPDATA%\costats\antigravity\agy-usage-blocked.json`. Delete that file to retry sooner.

To check usage by hand from Git Bash, set `MSYS_NO_PATHCONV=1` first, or use PowerShell.

The data matches the app server's summary but uses snake_case names. A `reset_time` of
`1970-01-01T00:00:00Z` means no reset is scheduled. `/usage` omits the account and plan.
costats reads `email` and `plan_tier` from the [CLI status line](https://antigravity.google/docs/cli/statusline/).
It starts a hidden CLI session with temporary settings and closes it after the read.
The session sends no prompt. The account and plan come from the existing agy sign-in.

T3 Code signs agy in with its own profile under `%USERPROFILE%\.t3\userdata`, stored in a
file rather than Credential Manager. If you signed in only through T3 Code, run `agy` once in a
terminal and sign in, so the standalone CLI has a login too.

## Requests

```
POST {scheme}://127.0.0.1:{port}/exa.language_server_pb.LanguageServerService/{Method}
Content-Type: application/json
Connect-Protocol-Version: 1
X-Codeium-Csrf-Token: {token}
```

Each request times out after 3 seconds.

| Method | Body | Used for |
|---|---|---|
| `RetrieveUserQuotaSummary` | `{"forceRefresh":true}` | Quota pools and buckets (source of truth) |
| `GetUserStatus` | `{"metadata":{"ideName":"antigravity",...}}` | Email, plan, per-model fallback rows |

How costats treats each response:
- 401/403 means the token was wrong. costats moves on to the next endpoint, and reports
  "rejected" only if no endpoint succeeds.
- 404/501 on the summary call means an older server. costats falls back to the per-model
  `quotaInfo` rows in `GetUserStatus`.
- Any other failure means the port is wrong or dead, so costats tries the next endpoint.

## Quota model

`RetrieveUserQuotaSummary` returns groups of buckets:

```json
{"response":{"groups":[
  {"displayName":"Gemini Models","buckets":[
    {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.8,"resetTime":"2026-11-30T01:21:06Z"},
    {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.48,"resetTime":"2026-12-06T03:24:02Z"}]},
  {"displayName":"Claude and GPT models","buckets":[
    {"bucketId":"3p-5h","window":"5h","remainingFraction":1},
    {"bucketId":"3p-weekly","window":"weekly","remainingFraction":1}]}]}}
```

- Two pools share quota: **Gemini** (`gemini-*`) and **Claude + GPT** (`3p-*`). Each pool has
  a 5-hour window and a weekly window.
- The widget's first bar shows the Gemini 5-hour bucket and its second bar the Gemini weekly
  bucket. The Claude + GPT pool is parsed but not shown.
- Extra groups (for example a weekly-only "Gemini 4 Argon" group) are used only when the
  standard bucket for that window is missing.
- Proto3 JSON drops zero values. A bucket with a future `resetTime` but no
  `remainingFraction` is therefore exhausted, while a bucket with neither field has unknown
  usage and is ignored.
- The plan chip shows Simply, Plus, Pro or Ultra. It comes from `userTier.name` (for example
  "Google AI Pro" → Pro; any other named tier → Simply), falling back to
  `planInfo.planName`, which shows "Pro" even for Ultra subscribers.
- The per-model rows in `GetUserStatus` do not match the summary buckets, so costats uses
  them only when the summary is unavailable.

## Cost

The Cost section estimates what the tokens Antigravity used would cost at Google's API list
prices. It is not a bill: Antigravity charges quota, not dollars.

Token counts come from Antigravity's per-conversation SQLite stores. costats reads every
`conversations\*.db` under:
- `%USERPROFILE%\.gemini\<app_data_dir>\` (desktop app, IDE and the standalone CLI);
- `%USERPROFILE%\.t3\userdata\providers\antigravity\<hash>\<app_data_dir>\` (agy run by
  T3 Code).

Each store has a `steps` table and a `gen_metadata` table whose blobs are untyped protobuf.
costats decodes only the model and usage fields, never prompts or responses, and opens each
file read-only. The field layout follows T3 Code's reader (`antigravityUsageReader.ts` in
pingdotgg/t3code):
- Usage fields: 2 uncached input, 5 cache read, 4 cache write, 3 output, 9 thinking,
  10 response. Output is the larger of field 3 and thinking + response, and thinking is part
  of output.
- Steps carry timestamps and generations usually don't. The same call is often stored in both,
  and in a parent and a sub-agent conversation, so copies that share a usage ID (fields 11, 12
  or 7) count once. A generation with no matching step takes the conversation's start time.
- When a record names a role instead of a model (for example `gemini-flash-worker-agy`),
  costats uses the name another record gives the same numeric model ID, then a built-in ID
  table.

Effort and routing variants are priced as their base model: `gemini-4-neon-xhigh` and
`gemini-pro-orchestrator-neon` as `gemini-4-neon`, `gemini-pro-orchestrator` as
`gemini-4-carbon`, `gemini-4-hydrogen-orchestrator` as `gemini-4-hydrogen`. Flash routing labels
(`gemini-3-flash-a`, `-b`, `-agent`, `-agent-a`, `-agent-b`) are priced as `gemini-3.5-flash`,
and `gemini-3.1-pro` and `gemini-3-flash` as their LiteLLM `-preview` entries. Gemini rates come
from LiteLLM's `gemini/<model>` entries (Google's own price, not a reseller's), or OpenRouter's
`google/<model>` when LiteLLM is unreachable. Claude models used through Antigravity are priced
like Claude Code's. A model with no price still counts its tokens, at $0.

Each call is priced at the rate in effect on its UTC date. The catalog holds only today's rate,
so `AntigravityUsageDigestor` keeps Google's former rates: Gemini 4 Carbon and Argon cost
$2 / $10 / $0.10 per million input, output and cache-read tokens through 2026-11-30 (now
$4 / $20 / $0.20), and Gemini 3.6 and 3.8 Flash cost $0.75 / $3.75 / $0.075 through
2026-12-31. Add a row there when Google announces the next change.

A call whose prompt (uncached, cache-read and cache-write input) exceeds 200k tokens is billed
entirely at the model's long-context rates, as Google and Anthropic bill it. Gemini 4 models
have no long-context tier. A model with no cache-write rate bills cache writes at its input
rate.

Known gaps:
- Model ID 1669 (`gemini-flash-worker-agy`, the sub-agent worker) is priced as Gemini 4
  Hydrogen only because T3 Code's ID table says so. No record names it concretely.
- Antigravity stores 0 cache-write tokens (field 4) even for Claude, so Claude prompt caching
  is priced at the plain input rate rather than 1.25×, which slightly understates Claude cost.

The digest is recomputed at most every 5 minutes, and a store is decoded again only when its
size or write time, or its WAL's, changes.

## Why not call the cloud API directly

Other tools call `daily-cloudcode-pa.googleapis.com` (`v1internal:retrieveUserQuotaSummary`)
with Antigravity's OAuth token. costats does not, because that requires:
- reading Antigravity's token from Windows Credential Manager (`gemini:antigravity`);
- refreshing the token with Antigravity's own OAuth client, which is a Terms of Service gray
  area, or running agy anyway to refresh it;
- copying Antigravity's client identity (User-Agent) and project lookup to get complete
  results.

`agy /usage` makes the same call with agy's own token, client and refresh, so costats needs
none of the three.

## Prior art

- [CodexBar](https://github.com/steipete/CodexBar/blob/main/docs/antigravity.md): source
  order, the summary-first parsing, the pool mapping, and the `agy -p /usage` fallback with its
  version gate and auto-update switch.
- [AntigravityQuota](https://github.com/Henrik-3/AntigravityQuota): Windows process and port
  discovery, and the zero-value rule.
- [antigravity-panel](https://github.com/n2ns/antigravity-panel): hub-file discovery and the
  bucket data model.

## Troubleshooting

- **"Antigravity not found"**: costats found neither a running Antigravity app nor a
  signed-in `agy`. Run `agy` once in a terminal and sign in, or open the Antigravity app. To
  check which app servers costats can see, look for `hub_*.json` files under
  `%USERPROFILE%\.gemini\*\daemon\`.
- **"Could not read quota through agy"**: an `agy` session is running but `agy /usage` failed.
  Run `agy -p /usage --output-format json` in a terminal to see the error.
- **"agy /usage returned no quota data"**: agy ran but its output had no quota groups. A new
  agy build may have changed the format.
- **"Antigravity rejected the request"**: the CSRF token did not match. This usually means a
  stale hub file points at a restarted server. Restart Antigravity so it writes a fresh file.
- **"Antigravity returned no quota data"**: a server answered but neither request held quota.
  The local protocol may have changed in a new Antigravity build.

The provider icon comes from [Lobe Icons](https://github.com/lobehub/lobe-icons).
