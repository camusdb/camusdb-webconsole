# Administration

**Administration** in the header opens the node views. Each view shows data for one node only: the
node behind the console's endpoint. The exception is the **Cluster** scope of the **Activity** tab.

| Tab | Who can see it, with authentication on |
| --- | --- |
| **Node** | A superuser, or a user with the `MONITOR` privilege |
| **Activity** | Each user. A user who is not a superuser sees only the rows of that user. |
| **Engine stats** | A superuser |
| **Statements** | A superuser |
| **Index usage** | A superuser |
| **Variables** | A superuser |
| **Backups** | A superuser |

To give a user the `MONITOR` privilege:

```sql
GRANT MONITOR ON *.* TO user;
```

The console checks the privilege when it connects. After a grant, connect again.

## Node

The **Node** tab shows the disk, CPU and memory of the node. It uses the server's node stats call:
`GET /v1/admin/stats` over REST, or `GetNodeStats` over gRPC.

| Area | Shows |
| --- | --- |
| **Disks** | Each volume that the engine writes to: the used part, the free space, the engine's own files, and the write watermark (`min_free_disk_bytes`) |
| **CPU** | The server process's part of all processors over the last minute, the processor count, and the host load averages |
| **Memory** | The host memory in use (the cgroup limit, if there is one), the process working set, and the managed heap |

- *Below watermark* means that the node refuses writes with `CADB0536`.
- *Low* means less than 4 times the watermark.
- A disk bar turns orange at 90% used.
- *No limit* means that the heap has no limit.
- If the node could not read a value, the tab shows the value and the reason.
- **Take reading** reads the values again. **Auto every 5s** reads them each 5 seconds.
- With more than one endpoint, the **Node** list selects the node to read.

## Activity

The **Activity** tab shows the open transactions and the running statements. Use it to find a
transaction that blocks other work, and to end it. The tab runs `SHOW TRANSACTIONS` and
`SHOW QUERIES`, or `SHOW CLUSTER TRANSACTIONS` and `SHOW CLUSTER QUERIES` with the **Cluster** scope.

An explicit transaction stays open between its statements. While it waits for its client, it can hold
row locks and, with `transactional_ddl_enabled`, the DDL lock of its database. Other writes to the
same rows then fail with `CADB0502`, and other schema DDL of the database waits. CamusDB rolls back
an idle transaction after `transaction_idle_timeout_ms` (5 minutes by default).

**Open transactions** shows one row for each explicit transaction:

| Column | Shows |
| --- | --- |
| **transaction** | The id that `KILL TRANSACTION` takes, the node and the transport. *this console* marks the console's own transaction. |
| **user**, **client** | The user who began it (NULL with authentication off) and the client address |
| **state** | `idle`, `running`, `finalizing`, `killing` or `no client`. *holds locks* marks an idle transaction that wrote keys or holds the DDL lock. |
| **age**, **idle** | How long it is open, and how long it waits for its client |
| **keys written** | The rows, index entries and other keys that it wrote. Each one is a row lock. |
| **DDL lock** | *held* when a schema statement of the transaction holds the DDL lock of its database |
| **last SQL** | The last statement that it ran |

**Running statements** shows one row for each statement that runs now: its query id, user,
database, kind and phase, elapsed time, the rows returned, its transaction, and its SQL. The tab
leaves out its own `SHOW QUERIES`. With the server setting `query_activity_enabled` off, the server
lists no statement.

To end a transaction or a statement:

1. Find the row. **Only idle transactions that hold locks** hides the other transactions. **Filter**
   finds text in the SQL, the user, the database, the client address or the id.
2. Click the red button of a transaction to kill it, or the orange button of a statement to cancel
   it.
3. Read the dialog, and click **Kill transaction** or **Cancel query**.

The console sends the id as a bound parameter: `KILL TRANSACTION @id` or `CANCEL QUERY @id`. Each
node accepts the statement and sends it to the node that owns the id. The statement runs outside the
console's own transaction.

| Action | Result |
| --- | --- |
| **Kill** | CamusDB rolls back the transaction and releases its locks. Its client gets `CADB0565` on its next statement and on its `COMMIT`. |
| **Cancel** | The statement stops at its next row, and its client gets `CADB0554`. A cancel stops reads only. The button is disabled for a write, a schema change, and a statement whose parse has not ended. |

| Code | Meaning |
| --- | --- |
| `CADB0566`, `CADB0551` | No open transaction or running statement has this id now. It ended, or it belongs to another user. |
| `CADB0568` | The kill is in effect, but the rollback has not ended yet. Kill the transaction again to see whether it ended. |
| `CADB0569` | The kill is in effect, but the rollback failed. The transaction cannot commit. |
| `CADB0501` | The transaction committed before the kill, or its commit has an outcome that is not known. |
| `CADB0567`, `CADB0553` | The node that owns the id did not answer. Send the kill or the cancel again. |

- The kill button is disabled for the console's own transaction. Run `COMMIT` or `ROLLBACK` in the
  editor to end it.
- A user who is not a superuser sees and ends only the transactions and statements of that user.
- A `no client` row is the storage session of a transaction whose node stopped, usually in a crash. Its
  transport is `storage`, its user is NULL, and its client is the node that the transaction ran on. The
  session holds its locks until the server's `transaction_client_lease_ms` ends (10 s by default). Only a
  user who sees every transaction sees the row, and only a superuser can kill it sooner.
- With the **Cluster** scope, a node that does not answer shows as a warning above the lists.
- **Take reading** reads the lists again. **Auto every 5s** reads them each 5 seconds.
