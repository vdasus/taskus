# Taskus design

## Purpose

Taskus runs declarative data-transfer tasks of the form "take data from here, convert it, put it there".
Typical tasks:

- Read Excel files from a folder, insert each row into a database.
- Run a `select` against a database, write the result to an Excel file.
- Read an Excel file, send an e-mail for each row.
- Run a `select` against a database, call an external HTTP API for each row.
- Read Excel files with ids, call an HTTP API for each id.

A task is a YAML file. Taskus is a console executable with a `taskus.json` for logging; the machine that runs it needs neither the
.NET SDK nor the .NET runtime.

## Model

Every task is one pipeline: **source → map → sink**.

```csharp
public interface ISource { IAsyncEnumerable<Row> ReadAsync(CancellationToken ct); }
public interface ISink   { Task<UnitResult<Error>> WriteAsync(Row row, CancellationToken ct); }
```

- `Row` is a dictionary of field name to value (`IReadOnlyDictionary<string, object?>`). Tasks are declarative,
  so typed records add nothing.
- The map step turns a source row into a sink row. Each target field is a Scriban expression over `row`.
- Sources and sinks are registered by the `type:` value from the task file. A new transport is one class and one
  registration line.
- Reading is streaming (`IAsyncEnumerable`), so tens of thousands of rows do not need to fit in memory.
- Per-row results use `Result` / `UnitResult` from CSharpFunctionalExtensions. A failed row does not stop the run
  unless the error policy says so.

Longer flows (database → Excel, then Excel → HTTP API) are separate tasks run one after another.

## Command line

Parsed with Optionus.

```
taskus run tasks/import-clients.yaml        # one task
taskus run tasks/                           # every task in a folder
taskus run tasks/import-clients.yaml --dry-run
taskus validate tasks/                      # check task files without running them
taskus schema > task.schema.json            # JSON Schema of task files
taskus --version                            # print the version and exit
```

`--dry-run` reads and maps, logs what would be written, and writes nothing.

Exit codes: `0` success, `1` the run had row errors, `2` a task file is invalid or a run could not start.
An unexpected error in one task file is logged (message only, masked) and the next file still runs.

A run holds a lock on its task file until it ends (a lock file in the system temp folder). A second run of the
same task that starts meanwhile, for example because the previous scheduled run is still going, skips that task
with an error and exit code `1`: two runs would read the same input files and write every row twice. A dry run
and `validate` take no lock. The lock file stays in the temp folder and any account can use it, so a run under another
account (`sudo`) does not block later runs.

Ctrl+C or SIGTERM (`systemctl stop`, `docker stop`) stops the run. A unit whose sink keeps nothing on failure (a transaction `all`, the Excel sink) stops at
once: the transaction is rolled back, and the input stays for the next run. A unit whose sink keeps every written
row (row by row inserts, HTTP, SMTP) is finished first and its input is moved, because the next run would write
those rows again. A second Ctrl+C ends the process at once, also during a hung database call.

In a folder, the secrets file (`secrets.yaml` or the one given by `--secrets`) is not read as a task.
Windows Task Scheduler can act on these codes.

## Task file

```yaml
name: import-clients
source:
  type: excel
  folder: C:\in\clients
  pattern: "*.xlsx"
  sheet: Sheet1            # omit to read the first sheet, whatever its name
  processed: C:\in\clients\done
  failed: C:\in\clients\failed
map:
  code:  "{{ row.Code | string.strip }}"
  name:  "{{ row['Client name'] }}"
  limit: "{{ row.Limit ?? 0 }}"
sink:
  type: postgres
  connection: ${secret:pg_main}
  table: public.clients
  transaction: perRow      # perRow | all
onError: continue          # stop | continue
maxErrors: 100             # stop anyway after this many errors
report:
  folder: C:\out\reports   # run report as .xlsx
  mailTo: me@example.com
  when: onError            # always | onError | never
smtp: ${secret:smtp_main}
```

The file is read in three steps. YAML is turned into a JSON tree and `${secret:...}` references are replaced.
The tree is bound to typed records (`TaskOptions`): an unknown key is an error, so a typo such as `procesed:` stops
the task instead of being ignored. `type` values and HTTP `method` names may use any letter case. The bound task
is then checked by FluentValidation rules (required values, ranges, templates that parse, e-mail addresses,
`smtp` present where needed); every failed rule is reported at once, as `path: message`.

The same records produce the JSON Schema of task files, committed as `schema/task.schema.json` and printed by
`taskus schema`. Editors with a YAML language server (VS Code with the Red Hat YAML extension, JetBrains IDEs)
complete and check task files that start with:

```yaml
# yaml-language-server: $schema=https://raw.githubusercontent.com/vdasus/taskus/main/schema/task.schema.json
```

The schema is stricter than the loader in one way: it wants numbers and booleans unquoted, while the loader also
accepts them as quoted text.

### Folder sources

A source with `folder` and `pattern` (default `*.xlsx`) processes each matching file separately; each file is
one *unit*. The first sheet row holds the field names. Without `sheet` the first sheet (the leftmost tab in Excel) is
read whatever its name, so files saved by Excel in any language (`Sheet1`, `Lapas1`) work; `sheet` picks a sheet
by name. Empty rows are
skipped, and row numbers in the report are sheet row numbers. Excel lock files (`~$*.xlsx`) are ignored.

When nothing matches, the run ends with exit code `0` and writes nothing.

After a file is processed it moves:

- to `processed` when the sink completed it, including a `continue` run that skipped some rows (the report lists
  them; moving such a file to `failed` and running it again would duplicate the rows already written);
- to `failed` when the unit stopped or was rolled back;
- nowhere when the sink could not open (database or mail server unreachable, an expired certificate, no STARTTLS):
  nothing was read, so the next run retries the file.

If the move itself fails (no rights on the target folder, the file is locked), the unit is reported as failed with
"input not moved, the next run reads it again" and the run goes on with the next file. The rows are already
written, so the next run writes them a second time unless the file is moved by hand first.

`processed` and `failed` are optional; a file without a target folder stays in place. Without `processed`, the next
run reads a completed file again and writes its rows a second time, so each run with matching files logs a warning;
leave it out only for tasks that are run by hand. When `processed` is set and the sink keeps written rows (`http`,
`smtp`, a database with `transaction: perRow`), `failed` is required: a file that stopped would otherwise stay in
place, and every next run would write the rows before the failed one again. A name clash in the target
folder adds a timestamp to the file name.

A `postgres` or `odbc` source is one unit: the result of `query`. When two result columns share a name, only the last
one is read and the log gets a warning; give them aliases. Two sheet columns with the same header are treated the same way. An `http` source is one unit: one API response.

### Units

A unit is the scope of one sink session: one Excel output file, one database transaction, one SMTP connection.
The run report has one section per unit.

### Mapping and templates

Mapping expressions and e-mail templates use one engine: Scriban. Templates live inside the task file.
Without `map`, source rows pass to the sink unchanged.

A value that is a single `{{ expression }}` keeps the type of the expression (number, date, null), so a database
sink receives typed values. Any other value renders to text. Field names are case-sensitive inside templates:
`row.Code` reads the column `Code`; `row['Client name']` reads a name with spaces. A field that the source
does not have, such as a renamed column, fails the row for the `excel`, `postgres` and `odbc` sources, also in
`{{ row.Limit ?? 0 }}`: `??` is for empty values, not for missing columns. JSON objects may leave fields out, so for the
`http` source such a field reads as empty and the log gets one warning per field and run.

A template with text around the expression gives at most 10,000,000 characters; longer text fails the row.

Scriban rules to keep in mind: arithmetic on text fails the row (`"x" - 1`), except `*`, which repeats text
(`"x" * 2` is `"xx"`). A member of a null object fails the row (`row.company.name` when `company` is null);
`row.company?.name ?? '-'` reads it safely. A map key with spaces or accents is quoted in YAML (`"El. paštas":`).

```yaml
map:
  to:      "{{ row.email }}"
  subject: "Invoice {{ row.id }}"
  body: |
    Hello {{ row.name }},
    amount due: {{ row.amount | math.format "0.00" }}
```

### Errors

- `onError: stop` ends the run at the first failed row.
- `onError: continue` skips the failed row and records it in the report.
- `maxErrors` (default `100`, `0` means no limit) stops a `continue` run after the given number of errors,
  counted over all units of the run.

The default is `onError: stop`.

### Transactions (database sinks)

- `transaction: perRow` (default) commits each row separately. Failed rows go to the report; the other rows stay.
- `transaction: all` uses one transaction per unit (one input file). The first error, in mapping or in the
  database, rolls the unit back; the run goes on with the next unit unless `onError: stop`.

Inserts use one parameterised statement per unit. It is not prepared on the server: the parameter types come
from each value. Columns are the mapped field names. Taskus reads the column types
from the table and converts values to them: text to numbers, dates and booleans (invariant culture), Excel date
numbers to dates, empty text to `null` for non-text columns. Dates without a time zone are taken as local time.
A number written as text needs a decimal point: `12.50`. Text with a comma, `12,50` or `1,250`, is a row error,
because it cannot be told whether the comma separates decimals or thousands. A date written as text must be ISO 8601:
`2026-04-03` or `2026-04-03 10:30`. A time column takes `10:30` or an Excel time. Other text, such as `03.04.2026` or `03/04/2026`, is a row error, because it
cannot be told whether the day or the month comes first. A number with a fraction (`12.7`) for an integer column is
a row error too, not rounded.

Batches with a `batchSize` are not supported; add them when a task needs them.

### ODBC source and sink

`type: odbc` works like `postgres` with any database that has an ODBC driver: SQL Server, SQL Anywhere, Oracle,
MySQL and others. The connection string names the driver or a DSN (full example: `examples/excel-to-odbc.yaml`):

```yaml
sink:
  type: odbc
  connection: ${secret:sa_main}    # Driver={SQL Anywhere 17};Host=db:2638;ServerName=main;UID=taskus;PWD=...
  table: dba.clients
```

Taskus does not ship ODBC drivers. The driver must be installed on the machine that runs Taskus, with the same
bitness as `taskus.exe` (64-bit); on Linux also unixODBC. The `query` is in the database's own SQL dialect.

Compared with `postgres`, the `odbc` transport:

- quotes table and column names with `"` (ANSI); MySQL needs `sql_mode=ANSI_QUOTES`;
- passes dates as they are; there is no time zone conversion as for PostgreSQL `timestamptz`;
- gets types such as JSON, arrays or intervals as text, depending on the driver;
- reports driver errors as the driver words them (`ERROR [42P01] [...][ODBC ...]`).

For PostgreSQL itself, `postgres` stays the better choice: Npgsql is built into `taskus.exe` and needs no driver.

### Excel sink

The file name is a Scriban template; `unit` holds the input file name without extension (`query` for a
database source). `overwrite: true|false` (default `false`) controls an existing file; with `false` the unit fails
before reading, and the input stays in place. The file is saved under a temporary name (`<name>.tmp`) and then
renamed, so an existing file is replaced only by a complete new one. `sheet` names the sheet (default `Sheet1`). The sink always writes a
new file, so the name is exactly `sheet` and does not depend on the language of Excel that opens it; set
`sheet: Lapas1` for a Lithuanian name. Two units of one run
cannot write the same file, even with `overwrite: true`: the second unit fails and its input stays in place, so a
folder source with several files needs `{{ unit }}` in the file name.

The columns are all fields of all rows, in the order they first appear; a row without a field gets an empty cell. This
matters for an `http` source without `map`, whose JSON objects may leave fields out.

With `onError: continue` the file holds the rows that mapped without errors. With `onError: stop` an error leaves
no file. Rows are kept in memory until the unit ends.

```yaml
sink:
  type: excel
  folder: C:\out
  file: "clients_{{ date.now | date.to_string '%Y%m%d_%H%M' }}.xlsx"
  overwrite: false
```

### SMTP sink

Sends one e-mail per row. Mapped fields: `to` (several addresses separated by `,` or `;`), `subject`, `body`,
optional `cc`. `html: true` sends the body as HTML; Taskus does not escape values in it, so put row values through
`html.escape` (`{{ row.name | html.escape }}`), or a value such as `<a href="...">` becomes a working link in the mail. Server settings come from the task's `smtp` section.
With a `user`, the connection must be encrypted: TLS from the start on port 465, STARTTLS on any other port; a
server without STARTTLS fails instead of receiving the password in plain text. An anonymous relay may run without
encryption. The same applies to the report mail.
A sent e-mail cannot be recalled, so this sink never rolls back.

### HTTP sink

Calls an HTTP API once per row.

```yaml
map:
  id: "{{ row.Id }}"
sink:
  type: http
  method: POST                  # GET | POST | PUT | PATCH | DELETE, default POST
  url: https://example.com/api   # template over the mapped row
  headers:
    Authorization: "Bearer ${secret:api_token}"
  timeout: 30                   # seconds per attempt, default 100, at most 3600
  retry:
    attempts: 3                 # extra attempts after the first call, 0 to 10, default 3
    delay: 2                    # seconds before the first retry, 0 to 300, default 1
  rateLimit: 5                  # requests per second, 0.001 to 1000, default 0: no limit
```

- `url` is a template; `row` in it is the mapped row, e.g. `https://example.com/api/{{ row.id | html.url_encode }}`.
  The result must be an absolute `http` or `https` URL. Values are not encoded for you: without `html.url_encode`, a value such as
  `7/../admin?x=1` changes the path or the query of the call.
- A field that `url` or `body` reads but the mapped row does not have fails the row before the call, also under `??`:
  read as empty, it would turn `DELETE /clients/{{ row.id }}` into `DELETE /clients/`. Only for an `http` source without
  `map`, where rows may leave fields out, it reads as empty and the log gets one warning per field and run.
- POST, PUT and PATCH send the mapped row as a JSON object (`{"id":101}`) with a `Content-Length` header; GET and
  DELETE send no body.
- `body` replaces that default with a template over the mapped row, for nested or differently shaped JSON:

  ```yaml
  body: |
    {"data": {"id": {{ row.id }}, "name": {{ row.name | object.to_json }}}}
  ```

  Pass text values through `object.to_json`: it adds the quotes and escapes the value, so a name with a `"` keeps the
  JSON valid. The rendered body must be valid JSON, or the row fails before the call. `body` needs POST, PUT or PATCH.
- `headers` go on every request; `Content-Type` replaces the default `application/json`.
- Any 2xx status is success. Other statuses, network errors and time-outs fail the row; the error message holds
  the status and the response body (an HTML error page is left out, long bodies are cut).
- The response body is not kept. A call that reached the API cannot be undone, so this sink never rolls back.
- Redirects (3xx) are not followed: they fail the row. Following them would send custom headers such as an API key
  to another host and turn a POST into a GET. The same holds for the `http` source.

### HTTP retries and rate limit

The `http` source and sink share these settings.

- Without a `retry` section there are no retries. With it, network errors, time-outs and statuses 408, 429 and
  5xx are retried `attempts` times. Other 4xx statuses mean the request itself is wrong and are not retried.
- POST and PATCH are not idempotent: after a time-out, a lost answer or a 500, 502 or 504 the server may already have
  done the work, and a retry would do it twice. These methods retry only when the request surely was not processed:
  the connection could not be made, or the status is 408, 429 or 503.
- The delay doubles with every attempt (exponential backoff with jitter), starting at `delay` seconds.
  A `Retry-After` header from the server takes precedence, capped at 60 seconds so a single response cannot
  stall a scheduled run.
- Each retry is logged as a warning. After the last attempt the row (sink) or the unit (source) fails with the
  last error.
- `rateLimit` sets the minimum interval between requests: `5` means at most five requests per second, `0.5` one
  request every two seconds. Retries count against the limit. Rows are processed one at a time, so the limit is a
  plain interval, not a queue.
- `timeout` applies to each attempt.

Retries use Polly (`Polly.Core`). The rate limit is a few lines of Taskus code: a sequential pipeline does not
need a rate-limiting library.

### HTTP source

Reads rows from one JSON response.

```yaml
source:
  type: http
  method: GET                   # default GET; POST, PUT, PATCH may send a body
  url: https://example.com/api/clients
  body: '{"from": "{{ date.now | date.to_string "%Y-%m-%d" }}"}'   # optional template, sent as JSON
  headers:
    Authorization: "Bearer ${secret:api_token}"
  items: data.items             # dotted path to the array of rows; default: the response root
  retry:
    attempts: 3
```

- An array element that is an object is one row. Any other element (`[101, 102]`) becomes a row with one field,
  `value`. A single object is one row. A JSON `null` in place of the array is no rows.
- Nested objects and arrays stay nested, so a mapping can read `row.address.city`.
- Numbers become whole numbers (`long`) when they have no fraction, otherwise `decimal`.
- A failed call, a response that is not JSON, or a missing `items` path fails the unit; the report shows why.
- `url` and `body` are templates without `row` (for example, `date.now`).
- The whole response is read into memory, up to 100 MB; a larger response fails the unit. Pagination is not
  supported yet.

### Logging and reporting

- Logging is configured in the `Serilog` section of `taskus.json` next to the executable (format of
  Serilog.Settings.Configuration). The shipped file writes:
  - to the console, `Information` and above;
  - a text log per run, `taskus_<yyyyMMdd_HHmmss>_<process id>.log`;
  - a JSON log per run, `taskus_<yyyyMMdd_HHmmss>_<process id>.json`: one JSON object per line (Serilog `JsonFormatter`),
    with the message template and its properties as separate fields, for log tools and scripts.
- In a sink `path`, `{run}` becomes the run start time and the process id, so tasks that Task Scheduler starts in
  the same second do not share a log file (Windows would let only the first one write it). A relative path resolves against the log folder: `logs`
  next to the executable, or the folder given by `--logs`. An absolute path is used as is.
- Every run adds its own files, so at start Taskus deletes `taskus_*` files older than 90 days from the log
  folder. `--log-days=N` changes the age; `--log-days=0` keeps every file. Files written elsewhere through an
  absolute `path` are not deleted.
- When `taskus.json` cannot be read, Taskus prints the reason and ends with exit code `2`.
- Sinks, levels and output templates change in `taskus.json` without a rebuild. The executable includes the
  Console and File sinks; another sink package needs a rebuild with that package referenced.
- Without `taskus.json`, Taskus logs to the console and to a text file per run. Versions before 0.8.1 read
  `appsettings.json`; when only that file is found, Taskus says to rename it.
- Logging is structured: every message is a template with named properties (`{Task}`, `{Unit}`, `{Row}`,
  `{Url}`, ...), and the JSON log keeps them as separate fields. Events of a task also carry a `Task` property.

### Log levels

The minimum level is `Information` in the shipped `taskus.json`. To look into a problem, raise the detail for
one run with `--log-level` (`trace`, `debug`, `information`, `warning`, `error`); it overrides the settings file.
The console stays at `Information`; the files get the extra detail.

| Level         | What is logged                                                                                                                                                                                                                                        |
|---------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Error`       | A unit or run that failed with an exception; a report that could not be saved or sent                                                                                                                                                                 |
| `Warning`     | Row errors, failed units, a stopped run, HTTP retries                                                                                                                                                                                                 |
| `Information` | Unit start and summary (read, written, errors, time), task result, report saved or mailed, moved files                                                                                                                                                |
| `Debug`       | Task settings (no values from secrets), secrets count, files found, database host and database, prepared SQL and column types, commit and rollback, SMTP server, HTTP method, URL template, retry and rate limit, header names, output files, timings |
| `Trace`       | Every source row and mapped row (values), every HTTP call with status and time, every e-mail sent (recipient count only)                                                                                                                              |

Row values appear only at `Trace` and in the first ten rows of a dry run. Sinks never log row data themselves.

### Sensitive data in logs and reports

- Connection strings, passwords, HTTP header values and secret values are never logged on purpose.
- Values from `secrets.yaml` are also masked as `***` wherever they could still show up: in log properties and in
  the error texts of the run report (`.xlsx` and e-mail). This covers, for example, a token in a URL
  (`?key=${secret:api_token}`), which appears in HTTP error messages. Masked are: every top-level text secret,
  values of keys named like `password`, `pwd`, `token`, `secret`, `key` inside secret mappings, and `Password=`
  parts of connection strings. The percent-encoded form (`html.url_encode`) is masked as well. Values shorter than
  four characters are not masked.
- `logExclude` lists row fields whose values are replaced with `***` wherever rows are logged (trace and dry run):

  ```yaml
  logExclude: [email, personal_code]   # source and mapped field names, case-insensitive
  ```

Known limits (third iteration):

- Error texts can still quote a row value: a failed type conversion (`'abc' cannot be converted to integer`) or
  an HTTP URL built from row fields. `logExclude` does not apply to error texts or to the run report.
- A secret written directly into a task file, not through `${secret:...}`, is not known to the mask.
- For a unit that did not complete, `written` is `0` when the sink kept nothing: a transaction that was rolled
  back, an Excel file that was never saved. Otherwise it counts the rows that stay written.
- At the end of a run Taskus builds a summary: rows read, rows written, errors, and the first N errors with the
  source file, row number and reason. With several input files the summary has one section per file.
- `report.folder` saves the summary as an `.xlsx` file (sheets `Summary` and `Errors`). `report.mailTo` sends
  it by e-mail with the file attached. Both follow `report.when` (default `onError`). `mailTo` needs an `smtp`
  section.
- A dry run writes no report.

## Secrets

Connection strings and SMTP credentials live in `secrets.yaml` next to the executable. A task refers to them as
`${secret:<name>}`. `--secrets` points to another file. A value that is only a reference takes the secret as a
whole, so a secret can be a mapping (`smtp: ${secret:smtp_main}`); a reference inside longer text must point to a
text secret. `--secrets` takes the name of the plain file; a name with the extension `.sec` is rejected, because
the protected copy is found from the plain name.

```yaml
pg_main: Host=db;Database=main;Username=taskus;Password=...;SSL Mode=VerifyFull
smtp_main:
  server: smtp.example.com
  port: 587
  user: taskus
  password: ...
  from: noreply@example.com
```

On Windows, secrets are kept encrypted. `taskus secrets protect` encrypts `secrets.yaml` with Windows DPAPI into
`secrets.sec` (the same name with the extension `.sec`), reads it back to check it, and deletes `secrets.yaml`.
`taskus secrets unprotect` writes `secrets.yaml` back for editing and keeps `secrets.sec`. No password is involved:
Windows holds the key.

- By default the key belongs to the machine: any account on this machine can decrypt `secrets.sec`, so the Task
  Scheduler account does not matter. `--current-user` binds the key to the account that runs `protect`; the
  scheduled task must then run under that same account.
- `secrets.sec` copied to another machine (a backup, an e-mail, a commit) cannot be decrypted. It does not protect
  against code that already runs on the machine (or, with `--current-user`, under that account).
- `run` and `validate` on Windows read only `secrets.sec`. They stop with an error when only `secrets.yaml` exists
  (`run 'taskus secrets protect'`) and when both exist (delete the unprotected `secrets.yaml`), so a plain file
  left after editing is never used silently. No file at all means no secrets.
- Other systems have no DPAPI: Taskus reads `secrets.yaml` there as is, and `secrets protect` is refused. Allow only
  the account that runs Taskus to read the file (`chmod 600`).

Both files are in `.gitignore` and are never committed.

Secrets also need encrypted transport. Npgsql defaults to `SSL Mode=Prefer`, which falls back to plain text and
does not check the server certificate; use `SSL Mode=VerifyFull` (or `Require` with a self-signed server
certificate) and `Disable` only on purpose for a local database. Send API tokens only to `https://` URLs.

## Scope

| Kind    | Types                               |
|---------|-------------------------------------|
| Sources | `excel`, `postgres`, `odbc`, `http`         |
| Sinks   | `postgres`, `odbc`, `excel`, `smtp`, `http` |

Also: the run report, `run`, `validate`, `--dry-run`, HTTP retries and rate limit.

First iteration: Excel, PostgreSQL and SMTP transports, the `http` sink. Second iteration: the `http` source,
retries and rate limit.

Example tasks, a sample input file (`clients.xlsx`) and a secrets template are in `examples/`. A test maps the
sample rows through every example, so a broken example template fails the build.

Third iteration (planned):

- `logExclude` for error texts and the run report: drop or mask the values of listed fields in row errors, and
  build URLs in error messages without them; consider masking exception texts.
- Decide whether `logExclude` should also accept nested paths (`address.city`) for `http` source rows.

Not done yet, added when a task needs them: pagination for the `http` source, keeping the API response in the
`http` sink, batched database inserts.

## Solution layout

```
Taskus.slnx
global.json
Directory.Packages.props        # central package versions
src/Taskus/                     # console executable: Program.cs, App.cs, Logging.cs
src/Taskus.Core/                # library and NuGet package Taskus.Core: everything else
tests/Taskus.Tests/
examples/                       # sample tasks, secrets.yaml.example
schema/task.schema.json         # JSON Schema of task files, generated
Docs/
```

The task model, loading and validation, secrets, mapping, the pipeline and the transports live in the library
`Taskus.Core` (assembly and NuGet package of that name; namespaces stay `Taskus.*`). The `taskus` executable is a
thin layer over it: command-line parsing (`Program.cs`), the `run` and `validate` commands (`App.cs`) and Serilog set-up (`Logging.cs`).
The library exists for a second consumer, [Taskus Studio](https://github.com/vdasus/taskus-studio), a cross-platform
Avalonia editor for task files. Besides the task model and validation, Studio uses two public entry points:

- `TaskLoader.Parse(string text, string defaultName, JsonObject secrets)` loads and validates task file text held
  in memory; `defaultName` is the task name when the text has no `name`.
- `ExcelSource.ReadFile(IFileSystem fs, string file, string? sheet)` reads the rows of one Excel file, for a
  preview of a source.

The library API follows the needs of `taskus` and Studio and may change between minor versions.

Connectors are listed once, in `Connectors.All`: each entry is a `type` name with an optional source part and an
optional sink part, and each part holds its options record, its validator and its factory. JSON binding (a
`DefaultJsonTypeInfoResolver` modifier), the type check in `TaskLoader`, `TaskValidation`, the schema and
`CompositionRoot` read that list; Studio reads `Connectors.SourceTypes`, `SinkTypes`, `SourceOptionsType` and
`SinkOptionsType`. A new connector is one entry there plus its options record, validator and transport. Loading
connectors from plugin assemblies is not implemented; the list is the extension point for it.

There is no DI container: `CompositionRoot` is the one place that turns validated task options into a runner with its source, mapper and
sink. File access goes through `IFileSystem` (System.IO.Abstractions), created once in `App`; tests replace it
with `MockFileSystem`. Logging is the exception: Serilog and the configuration reader open their files themselves. A test checks that `schema/task.schema.json` matches the model; after changing `TaskOptions`, regenerate it
with `taskus schema > schema/task.schema.json`.

The database tests (`DatabaseTests`, category `Docker`) start PostgreSQL in Docker through Testcontainers and
run the `postgres` and `odbc` transports against it; the `odbc` cases use psqlODBC. Without Docker or without
the driver they are skipped, so building and testing Taskus needs neither. `TASKUS_DB_TESTS=required` turns a
skip into a failure; the Linux CI job sets it and installs psqlODBC.

Publishing:

```
dotnet publish src/Taskus -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

Every dependency is managed code (the ODBC driver itself is installed separately), so the result is `taskus.exe` plus `taskus.json`, which stays outside the
executable so it can be edited. Trimming is off. With `--self-contained false` the same command builds a
framework-dependent `taskus.exe` that needs the .NET 10 runtime. Releases ship both kinds for `win-x64`,
`linux-x64` and `osx-arm64` (on Linux and macOS the executable is `taskus`; the macOS build is not signed),
together with the `Taskus.Core` package (`.nupkg`), which a separate job of the release workflow pushes to nuget.org through Trusted Publishing (GitHub OIDC token
exchanged for a short-lived key; only that job has the `id-token: write` permission).

### Versioning

Both projects carry the same `<Version>` (`src/Taskus/Taskus.csproj`, `src/Taskus.Core/Taskus.Core.csproj`); a
release bumps both. Taskus Studio shares the major and minor version with Taskus: Studio `X.Y.n` works with Taskus
`X.Y.*`. Task file schema changes (a new or renamed key, a changed meaning of a field) are therefore made only in
minor releases. A patch release may tighten validation but does not change the schema.

## Dependencies

All dependencies are free and open source. Versions are pinned in `Directory.Packages.props`.

| Package                                 | Version | License      | Use                                  |
|-----------------------------------------|---------|--------------|--------------------------------------|
| Optionus                                | 0.9.0   | MIT          | Command-line parsing                 |
| Polly.Core                              | 8.8.1   | BSD-3-Clause | HTTP retries                         |
| YamlDotNet                              | 18.1.2  | MIT          | Task and secrets files               |
| System.IO.Abstractions                  | 22.3.0  | MIT          | File system access, testable         |
| FluentValidation                        | 12.2.0  | Apache-2.0   | Task file rules                      |
| Scriban                                 | 7.5.3   | BSD-2-Clause | Mapping expressions and templates    |
| Npgsql                                  | 10.0.3  | PostgreSQL   | PostgreSQL source and sink           |
| System.Data.Odbc                        | 10.0.14 | MIT          | ODBC source and sink                 |
| System.Security.Cryptography.ProtectedData | 10.0.14 | MIT       | `secrets.sec` (Windows DPAPI)        |
| MailKit                                 | 4.18.2  | MIT          | SMTP sink and report mail            |
| MiniExcel                               | 1.46.0  | Apache-2.0   | Excel source and sink, streaming     |
| CSharpFunctionalExtensions              | 3.7.0   | MIT          | `Result`, `Maybe`                    |
| Serilog                                 | 4.4.0   | Apache-2.0   | Logging                              |
| Serilog.Sinks.File                      | 7.0.0   | Apache-2.0   | Log file per run                     |
| Serilog.Sinks.Console                   | 6.1.1   | Apache-2.0   | Console log                          |
| Serilog.Settings.Configuration          | 10.0.1  | Apache-2.0   | Logging set up from taskus.json      |
| Microsoft.Extensions.Configuration.Json | 10.0.14 | MIT          | Reads taskus.json                    |

Tests:

| Package                     | Version | License      |
|-----------------------------|---------|--------------|
| xunit.v3                    | 4.0.2   | Apache-2.0   |
| xunit.runner.visualstudio   | 4.0.1   | Apache-2.0   |
| Microsoft.NET.Test.Sdk      | 18.11.0 | MIT          |
| AutoFixture                 | 4.18.1  | MIT          |
| AutoFixture.Xunit3          | 4.19.0  | MIT          |
| AutoFixture.AutoNSubstitute | 4.18.1  | MIT          |
| NSubstitute                 | 5.3.0   | BSD-3-Clause |
| FluentAssertions            | 7.2.2   | Apache-2.0   |
| TestableIO.System.IO.Abstractions.TestingHelpers | 22.3.0 | MIT |
| Testcontainers.PostgreSql   | 4.16.0  | MIT          |

FluentAssertions is pinned to 7.x: version 8 and later use a commercial license. EPPlus is not used for the
same reason. ClosedXML (MIT) is an alternative to MiniExcel if rich formatting is needed; it loads the whole
workbook into memory.

Pick the latest stable version when a dependency is added or updated, and check its license first.
