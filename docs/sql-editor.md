# SQL editor

The editor is [Monaco](https://microsoft.github.io/monaco-editor/), the editor of VS Code. Each tab
has its own title, timing and cancellable run.

## Run SQL

| Command | Key | Runs |
| --- | --- | --- |
| **Run statement** | Ctrl/Cmd+Enter | The statement at the cursor. With a selection, the selected text, and the button reads *Run selection* |
| **Run script** | Alt+X | Each statement of the tab, or of the selection, in sequence |

- On a line that ends with `;`, a cursor after the `;` selects the statement on that line, not the
  next statement.
- When the console runs a data tab again by itself, it runs the query that it wrote for the tab. It
  does not run the text in the editor, which you can change after the last run. For example, a data
  tab runs its query again after a save in the edit dialog.
- Before a run that has a `DROP TABLE`, a `DROP DATABASE` or a `TRUNCATE`, the console asks for
  confirmation. The dialog lists each of these statements. A script asks one time, before its first
  statement runs. If you cancel, no statement runs.

## Scripts

The console splits a script at each `;` that is not in a string, a backtick name, a comment or a
dollar-quoted body (`$$ … $$` or `$tag$ … $tag$`). It uses the rules of the server's
`SqlScriptSplitter` (see `Services/SqlScript.cs`). So a script can hold a `CREATE FUNCTION` whose C#
body has `;` in it.

- Each statement gets its own result tab.
- The run stops at the first statement that fails. The result tabs show how many statements did not
  run.
- **Stop** cancels the current statement and the statements after it.

## Transactions

Each statement commits by itself, unless a transaction is open. To open a transaction, run `BEGIN` or
`START TRANSACTION`. To close it, run `COMMIT` or `ROLLBACK`, or click **Commit** or **Rollback** in
the editor toolbar.

- While a transaction is open, the toolbar shows its database and the number of statements in it.
  The footer shows *transaction open*.
- The transaction belongs to the session, not to a tab. Each statement that the console runs for you
  goes in it: the statements of each tab, the data tabs, *Load more*, the cell edits, row edits and
  deletes in the grid, and the schema dialogs. The schema tree and the completion list read outside the transaction.
- Statements of the transaction run one at a time. A statement waits while another statement of the
  transaction runs.
- To set the isolation level, run `SET TRANSACTION ISOLATION LEVEL …` as the first statement after
  `BEGIN`. The console does not accept other words after `BEGIN`, `START TRANSACTION`, `COMMIT` or
  `ROLLBACK`. `BEGIN EDITION` is not a transaction statement: see the next item.
- `BEGIN EDITION 'name'` starts an edition block in the open transaction. It must be the first schema
  statement of the transaction, and `COMMIT` publishes the new
  [schema edition](schema-browser.md#schema-editions). Outside a transaction, the console refuses it.
  The block refuses row writes. *Open in editor* in the Editions dialog writes a block for you.
- A transaction belongs to the edition of the session when it starts. The console does not change the
  edition while a transaction is open.
- When a statement in the transaction fails, CamusDB rolls back the transaction. The console closes
  the transaction, and the error message tells you. **Stop** during a statement has the same result.
- A failed `COMMIT` also closes the transaction. The exception is `CADB0509`: the outcome of the
  `COMMIT` or `ROLLBACK` is not known. The driver waits at least 20 s for the answer of a `COMMIT` or
  `ROLLBACK`. When the answer is lost, or the server reports `CADB0509`, the driver sends the same
  statement again a limited number of times. When the outcome is still not known, the transaction
  stays open, and the toolbar shows *outcome not known*. Run the same `COMMIT` or `ROLLBACK` again to
  finish it. Until then, the console refuses each other statement. Do not run the statements again in
  a new transaction, because the writes can already be committed.
- After a `COMMIT`, the message shows the commit timestamp, for example
  `Transaction committed at HLC(1:1763820000000:3).` CamusDB orders two transactions that write the
  same row by this timestamp. A transaction that wrote nothing has no commit timestamp.
- When the console refuses a statement before it sends it, the transaction stays open. The message
  tells you.

What CamusDB does with schema DDL in a transaction depends on the cluster setting
`transactional_ddl_enabled`. The setting is on by default. At `BEGIN`, the console reads the setting
with `SHOW VARIABLES`, and the `BEGIN` message and the toolbar tooltip show its value. `SHOW VARIABLES`
needs a superuser. For other users, the console does not know the value, and the result message of a
schema DDL statement gives both cases.

With `transactional_ddl_enabled` on (the default):

| Statement | Result |
| --- | --- |
| `CREATE TABLE`, `CREATE TABLE … AS`, `DROP TABLE`, the table, column and index renames, `DROP COLUMN`, `DROP INDEX`, `DROP CONSTRAINT`, a nullable `ADD COLUMN` with no default, `ALTER TABLE … SET` and `RESET`, the view statements, the rename and drop of a materialized view, sequences, triggers, functions, extensions, and `COMMENT ON` a table, column, index or other object | Part of the transaction. The statements after it see the change. `COMMIT` makes it visible to other sessions, and `ROLLBACK` undoes it. |
| `ADD COLUMN` with a fill, `CREATE INDEX`, `ADD UNIQUE`, `ADD PRIMARY KEY`, `ADD CHECK`, `SET NOT NULL`, `ADD FOREIGN KEY` | Part of the transaction. On a table that other transactions write, CamusDB builds the index or checks the rows at once, and `COMMIT` makes the change readable. CamusDB refuses the statement with `CADB0538` when the transaction already wrote rows to the table or changed it. |
| `TRUNCATE`, `ALTER TABLE … REWRITE STORAGE`, `ALTER SEQUENCE … RESTART`, `CREATE MATERIALIZED VIEW`, `REFRESH MATERIALIZED VIEW`, `CREATE TABLE … RELINK` | Refused with `CADB0538`. The transaction is rolled back. |

- One transaction at a time can change the schema of a database. A transaction that waits for longer
  than 30 s gets `CADB0504`. Schema DDL outside a transaction also waits for that transaction.
- If the schema of the database changes after the first schema statement of the transaction, the
  `COMMIT` fails with `CADB0502`. Run the transaction again from `BEGIN`.
- The schema tree reads outside the transaction, so it shows a schema change only after `COMMIT`.
  When a transaction that changed the schema ends, the tree loads the database again.

With `transactional_ddl_enabled` off:

| Statement | Result |
| --- | --- |
| `TRUNCATE`, `ALTER TABLE … REWRITE STORAGE`, `ALTER SEQUENCE … RESTART` | Refused with `CADB0538`. The transaction is rolled back. |
| Other schema DDL, such as `CREATE TABLE`, `ALTER TABLE` and `DROP TABLE` | Commits at once. A `ROLLBACK` does not undo it. The result message tells you. |
| Schema DDL on a table that the transaction wrote before | The `COMMIT` fails with `CADB0502`, and the writes are lost. |

With the setting on or off, the server-level statements act in these ways:

| Statement | Result |
| --- | --- |
| `CREATE`, `DROP`, `ALTER` or `RENAME DATABASE` (also the edition and alias forms of `ALTER DATABASE`), `COMMENT ON DATABASE`, `CREATE`, `ALTER` or `DROP USER`, `GRANT` and `REVOKE` on a table or a database, `SET CLUSTER SETTING` and `RESET CLUSTER SETTING` | The console refuses it, and the transaction stays open. Each one commits at once, so a `ROLLBACK` could not undo it. The server refuses it with `CADB0538` too, and that refusal rolls the transaction back. |
| `GRANT` or `REVOKE` on a function, a procedure or an extension, for `PUBLIC` | Part of the transaction. `COMMIT` and `ROLLBACK` apply to it. |
| `GRANT` or `REVOKE` on a function, a procedure or an extension, for a user | Commits at once. A `ROLLBACK` does not undo it. The result message tells you. |
| `FLUSH PRIVILEGES`, `FLUSH SESSIONS`, `CANCEL QUERY` and `KILL TRANSACTION` | Runs at once, beside the transaction. The transaction stays open, and the result message tells you. |

- A transaction stays in one database. While it is open, the console does not switch to another
  database, so the tree cannot open the tables of another database.
- CamusDB rolls back a transaction that is idle for longer than its `TransactionIdleTimeoutMs`
  setting (5 minutes by default). The next statement then fails.
- Another session can end the transaction with `KILL TRANSACTION`, for example from the
  [Activity](administration.md#activity) tab. The next statement or `COMMIT` then fails with
  `CADB0565`, and the console closes the transaction.
- **Connect** in the Configure dialog, sign-out and the end of the session each roll back the open
  transaction.

## Highlighting and completion

`wwwroot/js/camus-sql.js` gives highlighting and completion for CamusDB SQL. Its keyword and function
lists come from the server's lexer and scalar function registry.

- The dark editor theme uses the code colors of camusdb.github.io: keywords in violet, string literals
  in green, functions in light blue and backtick names in blue. The light theme uses darker shades of
  the same colors. Both are in `themes` in that file.
- The body of an inline function or trigger, between dollar quotes, gets the colors of Monaco's C#
  language.
- Some words get a color only where the server gives them a meaning. For example, `INTERVAL` is a
  keyword only before its value (`INTERVAL '7 days'`, `INTERVAL 3 HOUR`), and `interval` is a type only
  after `::` or `AS` in a `CAST`. `AGE`, `DEGREES` and `RADIANS` are functions only before a `(`. In
  other places these words are plain names, so a column named `interval` or `age` keeps the color of a
  name.
- `USING` is a reserved word, as in PostgreSQL. A table or column named `using` needs backticks. The
  dialogs and the completion list add them.
- The completion list also has the tables of the session database, and the columns of each table that
  the statement names.
- After `FROM`, `JOIN`, `INTO`, `UPDATE` or `TABLE`, the tables come first. After the `USING` of
  `DELETE … USING`, the tables also come first.
- The queries of a `WITH` clause are in the list as tables, and a query hides a table with the same
  name. The columns of a query are in the list only when its definition has a column list, as in
  `WITH totals (account, amount) AS (…)`.
- After `alias.` or `table.`, the list has only the columns of that table.
- A name that is a keyword, or that is not a plain identifier, goes in with backticks.

`SchemaCompletionSource` reads the names with `SHOW TABLES` and `SHOW COLUMNS FROM`. It keeps them
until the session changes, or until a `CREATE`, `ALTER`, `DROP`, `RENAME` or `TRUNCATE` runs from the
editor.

## Query history

The clock button shows each statement that ran from a query tab, newest first. Each entry has the
database, the time, the duration, the row count and the error.

- Search by SQL, database or error text.
- To open an entry's SQL in a new tab, double-click it. Or select it and click *Open in new tab*.
- The history keeps 200 entries in `localStorage`, under the key `camusdb.webconsole.history`.
- It does not keep a statement longer than 50,000 characters.
- In a statement with `IDENTIFIED` (`CREATE USER`, `ALTER USER`), each string literal is stored as
  `'********'`. So the history never keeps a password.

For how the grid shows the results, see [Results](results.md).
