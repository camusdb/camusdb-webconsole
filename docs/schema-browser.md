# Schema browser

The sidebar shows the databases, and the tables, sequences and functions of each database.

| Object | Read with |
| --- | --- |
| Databases | `SHOW DATABASES` |
| Tables | `SHOW TABLES` |
| Columns | `SHOW COLUMNS FROM` |
| Indexes | `SHOW INDEXES FROM` |
| Foreign keys, and the enum values of a [data tab](results.md#keys-and-enums-in-a-data-tab) | `SHOW CREATE TABLE`, because no other statement lists them |
| Sequences | `SHOW SEQUENCES`. They come after the tables |
| Functions | `SHOW FUNCTIONS`. They come after the sequences |
| Triggers | `SHOW TRIGGERS ON`. They come after the foreign keys of their table |
| Database aliases | `SHOW DATABASE ALIASES` |
| Schema editions | `SHOW EDITIONS`, with the tables of a database |

- Hover a foreign key to see its columns, its parent table and its `ON DELETE` and `ON UPDATE`
  actions.
- Hover a sequence to see its start, increment, bounds, cache and owner.
- A function shows its signature and return type. Hover it to see its language, its owner and what
  the node did with it: `not compiled`, `compiled` or `failed: …`. A failed function has a red icon.
  Each node compiles a function at its first call, so the state is for the node that answered.
- A trigger shows `BEFORE` or `AFTER`. Hover it to see its events and its form: an inline C# body
  and the user that its SQL runs as, or an extension type.
- A server older than inline functions refuses `SHOW FUNCTIONS` and `SHOW TRIGGERS`. The tree then
  shows no functions and no triggers, and the rest of the tree loads.
- Type in the filter box to filter by name.
- Drag the edge of the sidebar to change its width.
- Click a database to make it the session database.
- Double-click a table to put `SELECT * FROM {table} LIMIT 100` into the active tab.
- Double-click a sequence to put `SHOW CREATE SEQUENCE {sequence}` into the active tab.
- Double-click a function to put `SHOW CREATE FUNCTION {function}` into the active tab.
- Double-click a trigger to put `SHOW CREATE TRIGGER {trigger} ON {table}` into the active tab.

## Right-click menus

Each *Drop* item asks for confirmation.

| Object | Items |
| --- | --- |
| Database | *Create a Table*, *Create a Function*, *Schema Editions*, *Rename Database*, *Drop Alias 'name'* (one for each alias), *Drop Database* |
| Table | *Edit/View Data*, *Rename Table*, *Drop Table*, *Export Table*, *Add a Column*, *Add an Index*, *Add a Foreign Key*, *Add a Trigger* |
| Column | *Rename Column* |
| Index | *Rename Index* |
| Foreign key | *Drop Constraint*. An index that the constraint created is also dropped |
| Sequence | *Show Create Sequence*, *Rename Sequence*, *Drop Sequence* |
| Function | *Show Create Function*, *Drop Function*. The server refuses the drop while a view or a `CHECK` constraint calls the function (`CADB0844`) |
| Trigger | *Show Create Trigger*, *Drop Trigger* |

The dialogs run ordinary SQL. For a change that they cannot make, type the SQL in the editor.

## Functions and triggers

*Create a Function* and *Add a Trigger* open no dialog. They put a `CREATE FUNCTION` or a
`CREATE TRIGGER … LANGUAGE csharp` statement into the active tab, with a short C# body. Edit the
statement, then run it.

- The server runs an inline function only when `inline_functions_enabled` is on, and an inline
  trigger only when `inline_triggers_enabled` is on. Both are off by default. When a setting is off,
  the statement fails with `CADB0841`.
- The body is dollar-quoted text: `$$ … $$`, or `$tag$ … $tag$` when the body holds `$$`.
- For the C# rules, see `docs/csharp-extensions.md` in the server repository.

## Create a table

The dialog builds each column from a name, a type, `NOT NULL` and a primary key flag.

- An `INT64` column accepts `nextval('seq')` as its default.
- A `NUMERIC` column takes a decimal default, such as `9.99`. The console writes it as
  `NUMERIC '9.99'`.
- A `JSONB` default, such as `{"tags": []}`, must be valid JSON. The console writes it as
  `JSONB '…'`.
- *Add foreign key* adds a single-column foreign key to an existing table or to the new table. An empty
  *Referenced column* refers to the parent's primary key. For a key with more than one column, use
  *Add a Foreign Key* after the table exists.

## Add a column

The dialog runs `ALTER TABLE … ADD COLUMN` with a type, a default, a comment and `NOT NULL`.

- Existing rows get a constant default.
- A function default, such as `now()`, applies to new rows only. So a `NOT NULL` column needs a
  constant default.
- The dialog does not offer `nextval()`, because the server does not keep that default on an added
  column.
- `JSONB` is in the type list, with the same default rules as in *Create a Table*.

## Add an index

Pick the columns. You can make the index `UNIQUE`.

On a `JSONB` column, the dialog creates a GIN index: `CREATE INDEX … USING GIN (col)`. A GIN index
indexes the contents of the JSON document. It has one column and cannot be unique. The schema tree
marks it with `(GIN)`.

## Add a foreign key

1. Pick the parent table.
2. Add one or more column pairs. The dialog proposes the parent's primary key.

The server checks all existing rows first. If a row has no parent, the statement fails with
`CADB0304`.

The foreign key dialogs offer `NO ACTION` and `RESTRICT` only. CamusDB refuses `CASCADE`, `SET NULL`
and `SET DEFAULT` with `CADB0533`.

## Rename

All rename items open one dialog. It shows the statement before it runs:

| Item | Statement |
| --- | --- |
| *Rename Database* | `RENAME DATABASE` |
| *Rename Table* | `ALTER TABLE … RENAME TO` |
| *Rename Column* | `ALTER TABLE … RENAME COLUMN` |
| *Rename Index* | `ALTER TABLE … RENAME INDEX` |
| *Rename Sequence* | `ALTER SEQUENCE … RENAME TO` |

- The new name must match `[a-zA-Z_][a-zA-Z0-9_]*`. The lexer accepts no other name, also not in
  backticks.
- The dialog refuses a name that another object of the same type has. It also refuses a change of
  letter case only.
- If you rename the session database, the session moves to the new name. It keeps its
  [schema edition](#schema-editions).
- *Rename Database* can keep the old name as an alias. See [Database aliases](#database-aliases).
- When a sequence gets a new name, the server updates each column `DEFAULT nextval('…')` that uses it.
- Open tabs, saved SQL and the query history keep the old name.
- A foreign key has no rename statement, so it has no *Rename* item.

## Database aliases

A database alias is an old name of a renamed database. A client that sends the old name reaches the
renamed database. The server's `docs/databases.md` gives all the rules.

- To make an alias, select *Keep 'name' as an alias* in the *Rename Database* dialog. The statement
  is `RENAME DATABASE old TO new WITH (ALIAS = true)`.
- An optional deadline, such as `7 days`, adds `DEADLINE = '7 days'`. The server removes the alias
  when the deadline passes. Without a deadline, the alias stays until you drop it.
- A database with aliases shows a link icon. Hover the icon to see each alias and its deadline.
- *Drop Alias 'name'* runs `ALTER DATABASE … DROP ALIAS …`. Only a superuser can run it. A client
  that still sends the old name then gets `CADB0010`.
- An alias reserves its name. The rename dialog refuses the name of an alias of another database.
  A rename back to an alias of the same database removes that alias.
- A database has at most 8 aliases.
- The session can use an alias as its database, from **Configure** or from `CamusDB:Database`. The
  tree marks the renamed database as active. An action in the tree moves the session to the current
  name of the database.
- A server older than aliases refuses `SHOW DATABASE ALIASES`. The tree then shows no aliases.

## Schema editions

A schema edition is a named version of the schema of a database. During a migration, the old version
of an application uses the previous edition, and the new version uses the new edition. Each database
starts with the edition `base`. The server's `docs/schema-editions.md` gives all the rules.

The tree reads `SHOW EDITIONS` with the tables of a database. During a live migration, the database
shows a badge with the name of the new edition, such as `→ v2`.

*Schema Editions* opens a dialog with the editions of the database, the newest first. Each row shows
the state, the parent edition, the creation time, the deadline, and the request counts of all nodes.
Times are in UTC.

| Button | What it does |
| --- | --- |
| *Use* | The console sends `database@edition` with each statement. The header shows the edition next to the database. |
| *Use no edition* | The console sends the database name only. During a migration, the server finds each name in the previous edition first, then in the new one. |
| *Changes* | Shows `SHOW EDITION 'name'`: each change of the live migration and what a rollback does to it. |
| *Deadline* | Runs `ALTER DATABASE … ALTER EDITION … SET (DEADLINE = …)`. *Remove deadline* sets `'none'`. A new deadline also opens a previous edition that the old deadline closed. |
| *Complete* | Runs `ALTER DATABASE … COMPLETE EDITION`, after a confirmation. You cannot undo it. If the server refuses because a client used the previous edition a short time ago (`CADB0859`), the dialog offers *Complete with FORCE*. |
| *Roll back* | Runs `ALTER DATABASE … ROLLBACK EDITION`, after a confirmation. The dialog shows the warning that names the objects that the server dropped. |
| *Open in editor* | Puts an edition block into the active tab: `BEGIN`, `BEGIN EDITION 'name'`, a place for the schema statements, and `COMMIT`. Run it with **Run script**. |

- The console's own statements count as use of its edition. A completion while the console uses the
  previous edition is refused with `CADB0859`. Select the new edition, or use FORCE.
- After a completion or a rollback, the server refuses the edition that it removed. A console on that
  edition goes to no edition.
- A switch to another database clears the edition. A database has its own editions.
- The edition is not kept after a reload of the page. To start with an edition, write
  `database@edition` in **Configure** or in `CamusDB:Database`.
- With an edition, the tree shows the names of that edition. With no edition during a migration,
  `SHOW TABLES` lists the names of both editions.
- A server older than editions refuses `SHOW EDITIONS`. The tree then shows no editions.

## Edit rows

*Edit/View Data* opens a data tab. It runs `SELECT *` and attaches the table's schema to the result.
This gives each row an **Edit** and a **Delete** action. They are also in the menu of a right-click on
the row, as *Edit row* and *Delete row*. You can also change one cell in the grid (see
[Change a cell](#change-a-cell)). The tab pages through the table, and it sorts and filters on the
server (see [Results](results.md#sort-and-filter)).

The tab stays a data tab while you run only the query that the console wrote for it. If you run other
SQL in the tab, the tab becomes a plain query tab, without the edit actions. The reason: the actions
find a row by the primary key values in the result, and other SQL can return rows of another table.
To get the actions again, use *Edit/View Data* again.

The rows belong to one database. When you make another database the session database, the rows stay on
the screen, but they are read-only: a change would go to the table with the same name in the other
database. The sort and the **WHERE** box also stop. A bar above the grid names the two databases, and
its **Switch to** button goes back. If you run the query of the tab on the other database, the tab
becomes a plain query tab with the rows of that database. The same rules apply between two
[schema editions](#schema-editions) of one database.

### Change a cell

Double-click a cell to change its value in the grid. You can also select the cell and press **Enter**
or **F2**, or right-click it and select *Edit cell*.

| Key | Result |
| --- | --- |
| **Enter** | Saves the value |
| **Tab** or **Shift+Tab** | Saves the value, and selects the next or the previous cell |
| **Esc** | Closes the editor. The cell keeps its value |
| A click outside the editor | Saves the value |

- The console runs `UPDATE … SET column = value WHERE primary key … RETURNING *`. The row in the grid
  gets the values that the server returns. The query does not run again, so the scroll position and
  the rows of **Fetch more** stay.
- A green bar marks each cell that a save changed. The marks go away when the query runs again.
- If the value is not correct for the column type, or the server refuses it, the editor stays open
  with the error. Correct the value, or press **Esc**.
- A value that did not change writes nothing. A `NULL` cell starts empty, so an empty value keeps
  `NULL`.
- To write `NULL`, right-click the cell and select *Set to NULL*. A `NOT NULL` column does not have
  this item.
- A `BOOL` cell gets a list with `true` and `false`. A new choice saves at once.
- A double-click on a `JSONB` cell opens the JSON dialog, because a document needs more space than a
  cell has. See *Change a JSON document*.
- A primary key cell and a `BYTES` cell cannot change in the grid.
- If no row has the primary key now, nothing changes, and a message tells you. For example, another
  session deleted the row.
- In an open transaction, the `UPDATE` is part of the transaction. The first save in the transaction
  tells you so.

### Change a JSON document

The JSON dialog changes one `JSONB` cell of a data tab. To open it, double-click the cell, or press
**Enter** or **F2** on the selected cell. You can also right-click the cell and select *Edit JSON*.

**Tree** shows one row for each key and each array item. It opens the first two levels.

| Key or action | Result |
|---|---|
| Double-click a value, or **Enter** or **F2** | Opens an editor for the value, with a list to change its type |
| **Enter** in the editor, or a click outside it | Keeps the value in the document. Nothing goes to the server before **Save** |
| **Shift+Enter** in the editor of a string | Adds a line |
| **Esc** in the editor | Keeps the old value |
| **↑**, **↓**, **Page Up**, **Page Down**, **Home**, **End** | Moves the selection |
| **→**, **←** | Opens or closes an object or an array |

- The filter finds text in the keys and in the values. The tree then shows only the hits, with the keys
  above them. If the key of an object or an array is a hit, its contents stay in the tree.
- The path of the selected row is at the bottom, such as `$.tags[0]`.
- The tree changes values only. To add, remove or rename a key, or to move an array item, use **Code**.

**Code** shows the document as text. The text must be one JSON document before you can go back to
**Tree** or save.

- **Save** writes the `JSONB` column and no other column. The row in the grid gets the values that the
  server returns, as for each other cell. A document that did not change writes nothing.
- If the server refuses the document, the dialog stays open with the error.
- A value that you did not change keeps all its digits, such as `12345678901234567890123` or `1.50`.
- The **NULL** box is SQL `NULL`. A `NOT NULL` column does not have it. The type *null* in the tree is a
  JSON `null`.
- **Esc** closes the dialog only when the document has no changes. **Cancel** discards the changes.

### Values

These rules apply to the edit dialog and to a change in a cell.

- The edit dialog comes from the column schema. Primary key fields are read-only. A nullable field
  gets a **NULL** toggle.
- The console checks each value against the column type before it builds the statement.
- An integer value must be in the range of its type. `SMALLINT` is 16 bits, and `INT` and `INTEGER`
  are 32 bits. A column made before the server enforced these widths shows as `INT64` and keeps the
  64-bit range.
- `UPDATE` and `DELETE` find the row by its primary key. A table without a primary key has both
  actions disabled, with a *Primary key required* hint. If the result does not hold each primary key
  column, the console refuses the change, because part of a composite key can find more than one row.
- A `NUMERIC` value is written as `NUMERIC '…'`, in `SET` and in the `WHERE` on the primary key. The
  reason: a bare decimal is a `FLOAT64` literal, and a `NUMERIC` compares with a float as a double.
- A `DATETIME` value is UTC. You can type the form that the grid shows (`2026-01-02 03:04:05.000`),
  ISO-8601, or a date only. The console writes the value as ISO-8601 UTC text, such as
  `'2026-01-02T03:04:05Z'`, because the server takes only that form.
- In the edit dialog, a `JSONB` field opens with the document indented, in a multi-line field. The text
  must be one JSON document. The console writes it on one line as `JSONB '…'`. The text `null` is a JSON
  `null` document. The **NULL** toggle is SQL `NULL`.
- After a save in the edit dialog, or a delete, the grid runs the data tab's query again.

## Export a table

*Export Table* downloads the table as **CSV** or **JSON**.

- CSV uses CsvHelper, which quotes and escapes values correctly.
- JSON is an array of objects. Dates are ISO-8601, blobs are hex, and GUIDs use the `D` format.
- The export uses the same query path as the grid, so it stops at `MaxRows` rows. The dialog warns
  when it cut the result.
