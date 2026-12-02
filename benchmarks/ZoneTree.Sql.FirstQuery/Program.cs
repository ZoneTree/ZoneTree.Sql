using SQLitePCL;
using ZoneTree.Sql;

// first-query <zonetree-sql|sqlite> <directory>: opens the database the workloads
// benchmark wrote, runs SELECT balance FROM accounts WHERE id = 1, prints it and exits.
var engine = args[0];
var directory = args[1];
const string Sql = "SELECT balance FROM accounts WHERE id = 1";
if (engine == "zonetree-sql")
{
  using var db = ZoneTreeSqlDatabase.Open(directory);
  using var session = db.OpenSession();
  Console.WriteLine(session.ExecuteScalar(Sql));
  return;
}
Batteries_V2.Init();
raw.sqlite3_open_v2(Path.Combine(directory, "db.sqlite"), out var handle, raw.SQLITE_OPEN_READWRITE, null);
raw.sqlite3_prepare_v2(handle, Sql, out var statement);
Console.WriteLine(raw.sqlite3_step(statement) == raw.SQLITE_ROW ? raw.sqlite3_column_int64(statement, 0) : -1);
raw.sqlite3_finalize(statement);
raw.sqlite3_close_v2(handle);
