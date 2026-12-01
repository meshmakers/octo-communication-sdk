---
description: PostgreSqlWrite@1 - configuration, value typing, transaction, and the rules that keep row values and credentials out of logs and errors.
applies_to: src/Sdk.PostgreSqlNodes/**, tests/Sdk.Common.Tests/PostgreSql/**
---

# `PostgreSqlWrite@1`

Upserts or deletes rows of an external PostgreSQL table by key. Package `Meshmakers.Octo.Sdk.PostgreSqlNodes`, the only
one that references Npgsql; an adapter adds the node with `AddPostgreSqlNodes()` on its `IDataPipelineBuilder`.

**Invariant: a row value or the password leaves the process only as a bound parameter or as connection credential of
the configured database.** Every rule below that looks strict serves it.

```yaml
- type: PostgreSqlWrite@1
  path: $.customers                  # array: one batch; object: one row
  serverConfiguration: crm-database  # name of a System.Communication/PostgreSqlConfiguration
  table: sales.customer              # table or schema.table
  operation: Upsert                  # Upsert | Delete, no default
  keyColumns: [tenant, customer_no]
  columns:
    - column: tenant
      value: north                   # constant
    - column: customer_no
      valuePath: $.number            # relative to the row
    - column: name
      valuePath: $.name
    - column: revenue
      valuePath: $.revenue
      dbType: Numeric                # optional cast
```

## Configuration

- `path`: an array is one batch, an object is one row, anything else fails. An empty array is a no-op: no connection is
  opened. Elements must be objects.
- `table`, `keyColumns`, `columns[].column`: ASCII letters, digits, `_`, `$`, not starting with a digit or `$`, at most
  63 characters. They are always quoted, so they are case-sensitive: write them as the database stores them
  (lower case unless the table was created with quoted names).
- A column has exactly one of `value` (scalar constant) and `valuePath`. A missing or null value is written as NULL, not
  as the default of the column. A key column without a value fails before the connection is opened.
- `valuePath` and `path` select one value; wildcards, filters and recursive descent are refused.
- `Upsert` is `INSERT … ON CONFLICT (keys) DO UPDATE` of the non-key columns (`DO NOTHING` when there are none). The
  table needs a unique index on exactly the key columns; without one PostgreSQL answers SQLSTATE 42P10
  (`InvalidColumnReference`).
- `Delete` uses only the key columns and ignores the others, so the same `columns` list works for both. A row that does
  not exist is no error.
- Each row is its own statement: when a batch holds one key twice, the last row wins.

Configuration entity: `Host` (one host name or address), `Port` (5432 when unset or 0), `Database`, `Username`, `Password`
and `TlsMode`. `TlsMode` arrives as number: `VerifyFull` 0 (chain and host name, against the trust store of the process;
an unset attribute reads as this), `Require` 1 (encrypted, certificate not verified), `Disable` 2. A missing password, a
missing `TlsMode` or an unknown number fails before connecting; there is no fallback to a weaker mode. Unless the mode is `VerifyFull`, a server that asks for
the clear text password is refused; SCRAM and MD5 work in every mode.

## Value typing

Every value is sent in text form with the parameter type left open, so PostgreSQL converts it to the type of the column:
a string reaches `uuid`, `timestamptz`, `numeric`, `boolean`, `jsonb` or an enum column as it stands. A number keeps its
JSON token, a boolean becomes `true`/`false`, an object or array becomes JSON text (for `json`/`jsonb`). The session
time zone is UTC. `dbType` adds a cast in front of the assignment, e.g. `Numeric` when `12.0` goes into an `integer`
column (PostgreSQL does not read `12.0` as integer, but assigns a numeric 12.0). A string that goes into a `json`/`jsonb`
column must be JSON itself. The key is not called `type`, because the YAML deserializer reserves that name and skips it
silently in nested objects. A Secret marker (`{"isSet": true}`) is refused.

## Transaction and errors

All rows are read and checked before the connection is opened, then written in one transaction, 500 rows per round trip.
An error rolls the batch back and fails the execution. There is no retry.

Errors are `PostgreSqlWriteException` and are rebuilt from known-safe parts: SQLSTATE with the condition name of
`PostgresErrorCodes`, the configured table's column, the constraint name (class 23 only), the row index. Never add
`MessageText`, `Detail`, `Hint` or `Where` of a `PostgresException`, nor the exception as inner exception:
PostgreSQL quotes values in them (`invalid input syntax for type integer: "abc"`) and `EtlDataOrchestrator` logs the
whole chain. A trigger can put values even into SQLSTATE, column and constraint, so an unknown SQLSTATE, a
foreign column name and a constraint name that contains a value of the batch are left out. Two limits of that filter: a
value shorter than four characters is found only when it is the whole constraint name (one-character values are part of
almost every name), and a value that is not in the batch, such as one a trigger reads from another table, is not covered.
When the connection is lost during the commit, or the server reports that with class 08, 40003 or 57P01 to 57P03 (a
connection pooler that lost its backend), the error says that the outcome is unknown.

Errors that do not come from the server are named by kind: `network error <code>`, `timeout`, `TLS handshake or
certificate validation failed`, otherwise `client error <exception type>`. A server without TLS answers `Require` and
`VerifyFull` with `client error NpgsqlException` while the connection is opened.

## Connection

Not pooled, one connection per execution: two tenants can never share one and no credential stays in Npgsql's
process-wide pools. The adapter reads the configuration when the pipeline is registered, so after a change of the
configuration (a new password, for example) deploy the pipeline or its data flow again, as for the SFTP nodes. Put the rows into one array instead of running the node per element
of a `ForEach@1`. Npgsql's logging and tracing are switched off for the same reason as the error texts; `Enlist` is off,
so an ambient transaction cannot change the one-transaction rule.

## Dry run

Reads and checks everything, opens no connection and records host, port, database, user, table, operation, column names
and the row count, never a value. Debug snapshots of an execution with debugging on show the pipeline data, rows
included, as for every node; the password is masked there.

## Tests

Unit tests: `Sdk.Common.Tests/PostgreSql`, with a fake `IPostgreSqlSession` for commit and rollback. What only a real
server proves (upsert and delete, value typing, rollback) is in `octo-mesh-adapter`: `PostgreSqlWritePipelineTests`.
