using System.Globalization;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// The native API reads a statement's current chunk a column at a time: GetChunkColumn gives a column's type,
/// NULLs and physical values over the rows from the current row on, which are what the getters read row by row,
/// and Advance moves over those rows as as many steps would.
/// </summary>
public sealed class ChunkReadTests : SqlTestBase
{
  const int Rows = 5000;

  static readonly string[] Columns = ["i", "r", "s", "b", "o", "d", "dt", "tm", "ts", "u", "j"];

  /// <summary>A table of every type, with NULLs at a different rhythm in each column, over several chunks.</summary>
  void CreateTypes()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, i INTEGER, r REAL, s TEXT, b BLOB, o BOOLEAN, d DECIMAL(12, 2), dt DATE, tm TIME, ts TIMESTAMP, u UUID, j JSON)");
    Exec("BEGIN");
    using var insert = Session.Prepare("INSERT INTO t VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12)");
    for (var id = 1; id <= Rows; ++id)
    {
      object[] values =
      [
        id,
        (long)id * 1_000_003 - 7,
        id * 0.25 - 100,
        "text " + id + new string('x', id % 17),
        Enumerable.Range(0, id % 9).Select(k => (byte)(id + k)).ToArray(),
        id % 3 == 0,
        Math.Round(id / 7m, 2),
        new DateOnly(2000, 1, 1).AddDays(id),
        new TimeOnly(id % 24, id % 60, id % 60),
        new DateTime(2020, 1, 1).AddSeconds(id * 37),
        new Guid(id, (short)id, (short)(id >> 3), 1, 2, 3, 4, 5, 6, 7, 8),
        $"{{\"n\":{id}}}",
      ];
      insert.Reset();
      for (var p = 0; p < values.Length; ++p)
      {
        // Column p of the table is NULL every (p + 2)th row, the key never.
        if (p > 0 && id % (p + 2) == 0)
          insert.BindNull(p + 1);
        else
          insert.Bind(p + 1, values[p]);
      }
      insert.Execute();
    }
    Exec("COMMIT");
  }

  /// <summary>A value read from a chunk column as GetValue reads it.</summary>
  static SqlValue ValueAt(ZoneTreeSqlChunkColumn column, int row)
  {
    if (column.IsNull(row))
      return SqlValue.NullOf(column.Type);
    var k = column.IsConstant ? 0 : row;
    return column.Type switch
    {
      SqlType.Real => SqlValue.Real(column.Doubles[k]),
      SqlType.Decimal => SqlValue.Decimal(column.Decimals[k]),
      SqlType.Uuid => SqlValue.Uuid(column.Guids[k]),
      SqlType.Text => SqlValue.Text(column.GetBytes(row).ToArray()),
      SqlType.Blob => SqlValue.Blob(column.GetBytes(row).ToArray()),
      _ => SqlValue.FromInt64(column.Type, column.Int64s[k]),
    };
  }

  static string Describe(in SqlValue v)
  {
    if (v.IsNull)
      return "NULL " + v.Type;
    return v.Type + " " + v.Type switch
    {
      SqlType.Text or SqlType.Blob => Convert.ToHexString(v.Span),
      SqlType.Real => v.Double.ToString("R", CultureInfo.InvariantCulture),
      SqlType.Decimal => v.DecimalValue.ToString(CultureInfo.InvariantCulture),
      SqlType.Uuid => v.Guid.ToString(),
      _ => v.Int64.ToString(CultureInfo.InvariantCulture),
    };
  }

  /// <summary>
  /// Reads every row of a statement both ways: each chunk's columns first, then the same rows through the
  /// getters, stepping; returns the rows read.
  /// </summary>
  static int AssertChunksReadAsGetters(ZoneTreeSqlStatement s)
  {
    var rows = 0;
    var columns = s.ColumnCount;
    while (s.Step())
    {
      var n = s.ChunkRows;
      Assert.That(n, Is.GreaterThan(0), "a current row is in a chunk");
      var expected = new string[n, columns];
      var nulls = new bool[n, columns];
      for (var c = 0; c < columns; ++c)
      {
        var column = s.GetChunkColumn(c);
        Assert.That(column.Count, Is.EqualTo(n));
        Assert.That(column.Type, Is.EqualTo(s.GetColumnType(c)), $"column {c}'s type is its bound type");
        AssertSpans(column);
        for (var i = 0; i < n; ++i)
        {
          expected[i, c] = Describe(ValueAt(column, i));
          nulls[i, c] = column.IsNull(i);
        }
      }
      for (var i = 0; i < n; ++i)
      {
        if (i > 0)
          Assert.That(s.Step(), Is.True);
        Assert.That(s.ChunkRows, Is.EqualTo(n - i));
        for (var c = 0; c < columns; ++c)
        {
          var value = s.GetValue(c);
          Assert.That(Describe(value), Is.EqualTo(expected[i, c]), $"row {rows}, column {c}");
          Assert.That(s.IsNull(c), Is.EqualTo(nulls[i, c]), $"row {rows}, column {c}");
        }
        ++rows;
      }
    }
    Assert.That(s.ChunkRows, Is.Zero, "no current row after the last");
    return rows;
  }

  /// <summary>The span of the column's physical type has its values; the others are empty.</summary>
  static void AssertSpans(ZoneTreeSqlChunkColumn column)
  {
    var length = column.IsConstant ? 1 : column.Count;
    var physical = column.Type switch
    {
      SqlType.Real => 1,
      SqlType.Decimal => 2,
      SqlType.Uuid => 3,
      SqlType.Text or SqlType.Blob => 4,
      _ => 0,
    };
    Assert.That(column.Int64s.Length, Is.EqualTo(physical == 0 ? length : 0));
    Assert.That(column.Doubles.Length, Is.EqualTo(physical == 1 ? length : 0));
    Assert.That(column.Decimals.Length, Is.EqualTo(physical == 2 ? length : 0));
    Assert.That(column.Guids.Length, Is.EqualTo(physical == 3 ? length : 0));
    Assert.That(column.Bytes.Length, Is.EqualTo(physical == 4 ? length : 0));
    Assert.That(column.Nulls.Length, Is.EqualTo(column.HasNulls ? length : 0));
    for (var i = 0; i < column.Count; ++i)
      Assert.That(column.IsNull(i), Is.EqualTo(column.HasNulls && column.Nulls[column.IsConstant ? 0 : i] != 0));
  }

  [Test]
  public void ReboundPointProjectionsMatchScansForAllTypes()
  {
    CreateTypes();
    var columns = string.Join(", ", Columns.Reverse()) + ", s, id, rowid";
    using var point = Session.Prepare($"SELECT {columns} FROM t WHERE id = ?");
    using var scan = Session.Prepare($"SELECT {columns} FROM t WHERE id + 0 = ?");
    foreach (var id in new[] { 1, 120, 13, 4096, 12, 1 })
    {
      scan.Bind(1, id);
      point.Bind(1, id);
      Assert.That(scan.Step(), Is.True);
      Assert.That(point.Step(), Is.True);
      for (var c = 0; c < point.ColumnCount; ++c)
        Assert.That(Describe(point.GetValue(c)), Is.EqualTo(Describe(scan.GetValue(c))));
      Assert.That(point.Step(), Is.False);
      point.Reset();
      scan.Reset();
    }
  }

  [TestCase("id")]
  [TestCase("code")]
  public void PlainPointProjectionsSwitchBetweenLayoutsOverflowAndNulls(string key)
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, code INTEGER NOT NULL UNIQUE, name TEXT)");
    Exec("INSERT INTO t VALUES (1, 1, 'old')");
    Exec("ALTER TABLE t ADD COLUMN n INTEGER DEFAULT 17");
    var large = new string('x', 9000);
    Exec("INSERT INTO t VALUES (2, 2, NULL, NULL), (3, 3, 'small', 30), (4, 4, ?, 40)", large);
    using var point = Session.Prepare($"SELECT n, name, name FROM t WHERE {key} = ?");
    foreach (var id in new[] { 2, 1, 3, 2, 4, 3, 1 })
    {
      point.Bind(1, id);
      Assert.That(point.Step(), Is.True);
      if (id == 2)
        Assert.That(Enumerable.Range(0, 3).All(point.IsNull), Is.True);
      else
      {
        Assert.That(point.GetInt64(0), Is.EqualTo(id == 1 ? 17 : 10 * id));
        var name = id == 1 ? "old" : id == 3 ? "small" : large;
        Assert.That(point.GetString(1), Is.EqualTo(name));
        Assert.That(point.GetString(2), Is.EqualTo(name));
      }
      point.Reset();
    }
  }

  [Test]
  public void ChunkColumnsHoldWhatTheGettersReadForEveryType()
  {
    CreateTypes();
    using (var s = Session.Prepare("SELECT * FROM t"))
      Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(Rows));
    // Through a filter's selection, a sort and a limit with an offset, which chunk the rows otherwise.
    using (var s = Session.Prepare("SELECT * FROM t WHERE id % 3 <> 1"))
      Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(Rows - (Rows + 2) / 3));
    using (var s = Session.Prepare("SELECT " + string.Join(", ", Columns.Reverse()) + " FROM t ORDER BY s DESC LIMIT 3000 OFFSET 7"))
      Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(3000));
    // Expressions compute their own vectors.
    using (var s = Session.Prepare("SELECT i + 1, r * 2, s || '!', length(b), NOT o, d * 2, date(dt, '+1 day'), ts, u, json_extract(coalesce(j, '{}'), '$.n') FROM t"))
      Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(Rows));
  }

  [Test]
  public void TypesAreTheBoundColumnTypesInEveryChunk()
  {
    CreateTypes();
    // Arms of other types meet in the column's type: every chunk, from either arm, has it.
    string[] queries =
    [
      "SELECT CASE WHEN id % 2 = 0 THEN i ELSE r END FROM t",
      "SELECT i FROM t UNION ALL SELECT r FROM t",
      "SELECT NULL FROM t UNION ALL SELECT s FROM t",
      "SELECT dt FROM t UNION ALL SELECT ts FROM t",
      "SELECT coalesce(i, r), iif(id > 100, NULL, s), nullif(i, 7) FROM t",
      "VALUES (1), (NULL), (2.5)",
    ];
    foreach (var sql in queries)
    {
      using var s = Session.Prepare(sql);
      Assert.That(AssertChunksReadAsGetters(s), Is.GreaterThan(0), sql);
    }
    // A column of the NULL type holds NULLs only.
    using var nulls = Session.Prepare("SELECT NULL FROM t");
    var rows = 0;
    while (nulls.Step())
    {
      var column = nulls.GetChunkColumn(0);
      Assert.That(column.Type, Is.EqualTo(SqlType.Null));
      for (var i = 0; i < column.Count; ++i)
        Assert.That(column.IsNull(i), Is.True);
      rows += column.Count;
      nulls.Advance(column.Count - 1);
    }
    Assert.That(rows, Is.EqualTo(Rows));
  }

  [Test]
  public void AConstantColumnHasOneValueForEveryRow()
  {
    using var s = Session.Prepare("SELECT 7, 2.5, 'x', x'0102', NULL, CAST('2026-01-02' AS DATE), 1.25");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.ChunkRows, Is.EqualTo(1));
    var constants = 0;
    for (var c = 0; c < s.ColumnCount; ++c)
    {
      var column = s.GetChunkColumn(c);
      AssertSpans(column);
      if (column.IsConstant)
        ++constants;
      Assert.That(Describe(ValueAt(column, 0)), Is.EqualTo(Describe(s.GetValue(c))));
    }
    Assert.That(constants, Is.GreaterThan(0), "a literal is a constant vector");
    Assert.That(s.Step(), Is.False);
  }

  [Test]
  public void BufferedResultsAreOneChunk()
  {
    CreateTypes();
    Exec("CREATE TABLE copy (id INTEGER PRIMARY KEY, s TEXT, r REAL)");
    using (var s = Session.Prepare("INSERT INTO copy SELECT id, s, r FROM t WHERE id <= 3000 RETURNING id, s, r"))
    {
      Assert.That(s.Step(), Is.True);
      Assert.That(s.ChunkRows, Is.EqualTo(3000), "RETURNING's rows are one chunk");
      s.Reset();
    }
    Exec("DELETE FROM copy");
    using (var s = Session.Prepare("INSERT INTO copy SELECT id, s, r FROM t WHERE id <= 3000 RETURNING id, s, r"))
      Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(3000));
    using (var s = Session.Prepare("PRAGMA table_info(t)"))
      Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(12));
  }

  [Test]
  public void ChunksWithoutRowsAreSkipped()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 20000)");
    using var s = Session.Prepare("SELECT id, v FROM t WHERE id % 4096 >= 4090");
    Assert.That(s.ChunkRows, Is.Zero, "no current row before the first step");
    Assert.That(() => s.GetChunkColumn(0), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));
    Assert.That(() => s.Advance(0), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));
    // 6 rows of every 4,096, scattered over chunks of which most hold none.
    Assert.That(AssertChunksReadAsGetters(s), Is.EqualTo(4 * 6));
    Assert.That(() => s.GetChunkColumn(0), Throws.TypeOf<ZoneTreeSqlException>().With.Property("Code").EqualTo(ZoneTreeSqlErrorCode.Misuse));
    s.Reset();
    Assert.That(s.ChunkRows, Is.Zero);
    using var none = Session.Prepare("SELECT id FROM t WHERE id < 0");
    Assert.That(none.Step(), Is.False);
    Assert.That(none.ChunkRows, Is.Zero);
  }

  [Test]
  public void ShortScansGrowAndReuseTheirBuffers()
  {
    Exec("CREATE TABLE r (id INTEGER PRIMARY KEY, k INTEGER, v TEXT)");
    Exec("INSERT INTO r SELECT value, value, CASE WHEN value % 3 = 0 THEN NULL ELSE 'x' END FROM generate_series(1, 5000)");
    Exec("CREATE INDEX r_k ON r(k)");
    foreach (var column in new[] { "id", "k" })
    {
      using var read = Session.Prepare($"SELECT id, v, id + ?1 FROM r WHERE {column} BETWEEN 1 AND ?2 ORDER BY {column} DESC");
      foreach (var count in new[] { 1, 50, 64, 5000, 13 })
      {
        read.Bind(1, 7);
        read.Bind(2, count);
        for (var id = count; id > 0; --id)
        {
          Assert.That(read.Step(), Is.True);
          Assert.That(read.GetInt64(0), Is.EqualTo(id));
          Assert.That(read.IsNull(1), Is.EqualTo(id % 3 == 0));
          Assert.That(read.GetInt64(2), Is.EqualTo(id + 7));
        }
        Assert.That(read.Step(), Is.False);
        read.Reset();
      }
    }
    Assert.That(Exec("UPDATE r SET v = 'y' WHERE k BETWEEN 1 AND 4000"), Is.EqualTo(4000));
    Assert.That(Query("SELECT count(*) FROM r WHERE v = 'y'"), Is.EqualTo("4000"));
  }

  [Test]
  public void AdvanceMovesAsStepsWould()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
    Exec("INSERT INTO t SELECT value, 'v' || value FROM generate_series(1, 20000)");
    using var s = Session.Prepare("SELECT id, v FROM t WHERE id % 5 <> 0");
    var random = new Random(7);
    Assert.That(s.Step(), Is.True);
    var expected = 1L;
    var moves = 1L;
    while (true)
    {
      Assert.That(s.GetInt64(0), Is.EqualTo(expected));
      Assert.That(s.GetString(1), Is.EqualTo("v" + expected));
      Assert.That(s.GetChunkColumn(0).Int64s[0], Is.EqualTo(expected), "the view starts at the current row");
      var left = s.ChunkRows;
      Assert.That(() => s.Advance(left), Throws.TypeOf<ArgumentOutOfRangeException>(), "past the chunk is Step's");
      Assert.That(() => s.Advance(-1), Throws.TypeOf<ArgumentOutOfRangeException>());
      var rowNumber = s.RowNumber;
      if (left == 1 || random.Next(4) == 0)
      {
        if (!s.Step())
          break;
        Assert.That(s.RowNumber, Is.GreaterThan(rowNumber));
        ++moves;
        if (++expected % 5 == 0)
          ++expected;
      }
      else
      {
        var k = random.Next(left);
        s.Advance(k);
        // Part reads tell rows apart by this count: each row moved over counts, as a step does.
        Assert.That(s.RowNumber, Is.EqualTo(rowNumber + k));
        moves += k;
        for (var i = 0; i < k; ++i)
        {
          if (++expected % 5 == 0)
            ++expected;
        }
      }
    }
    Assert.That(expected, Is.EqualTo(19999), "every row was visited, the last too");
    Assert.That(moves, Is.EqualTo(16000));
  }

  [Test]
  public void OutOfRowValuesStayReferencesUntilRead()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
    var blobs = new byte[10][];
    var texts = new string[10];
    for (var id = 0; id < 10; ++id)
    {
      // Even rows hold values past the out-of-row threshold (4096 bytes); row 5 holds NULLs.
      var length = id % 2 == 0 ? 10_000 + id : 10 + id;
      blobs[id] = id == 5 ? null : Enumerable.Range(0, length).Select(k => (byte)(k * 7 + id)).ToArray();
      texts[id] = id == 5 ? null : new string((char)('a' + id), length + 1);
      Exec("INSERT INTO t VALUES (?1, ?2, ?3)", id, blobs[id], texts[id]);
    }
    using var s = Session.Prepare("SELECT id, b, s FROM t");
    Assert.That(s.Step(), Is.True);
    Assert.That(s.ChunkRows, Is.EqualTo(10));
    var b = s.GetChunkColumn(1);
    var t = s.GetChunkColumn(2);
    for (var i = 0; i < 10; ++i)
    {
      Assert.That(b.IsNull(i), Is.EqualTo(i == 5));
      Assert.That(b.IsOutOfRow(i), Is.EqualTo(i % 2 == 0), $"row {i}");
      Assert.That(t.IsOutOfRow(i), Is.EqualTo(i % 2 == 0), $"row {i}");
      if (i == 5)
        continue;
      // A reference has the value's length, as GetLength gives it.
      Assert.That(b.Bytes[i].Length, Is.EqualTo(blobs[i].Length));
      Assert.That(t.Bytes[i].Length, Is.EqualTo(texts[i].Length));
      if (i % 2 == 0)
      {
        var row = i;
        Assert.That(() => s.GetChunkColumn(1).Bytes[row].Span.Length, Throws.InstanceOf<ArgumentOutOfRangeException>(), "a reference's bytes are not there");
      }
      else
        Assert.That(b.Bytes[i].Span.ToArray(), Is.EqualTo(blobs[i]));
    }
    Assert.That(b.GetBytes(5).IsEmpty, Is.True);
    // GetBytes reads a value whole and keeps it: the getters read it from there.
    Assert.That(b.GetBytes(2).ToArray(), Is.EqualTo(blobs[2]));
    Assert.That(b.IsOutOfRow(2), Is.False);
    Assert.That(b.Bytes[2].Span.ToArray(), Is.EqualTo(blobs[2]));
    Assert.That(Encoding.UTF8.GetString(t.GetBytes(0)), Is.EqualTo(texts[0]));
    s.Advance(2);
    Assert.That(s.GetInt64(0), Is.EqualTo(2));
    Assert.That(s.TryGetOutOfRow(1, out _), Is.False, "the view read it");
    Assert.That(s.TryGetOutOfRow(2, out _), Is.True, "nothing read it");
    Assert.That(s.GetLength(2), Is.EqualTo(texts[2].Length));
    Assert.That(s.GetBlob(1), Is.EqualTo(blobs[2]));
    Assert.That(s.GetString(2), Is.EqualTo(texts[2]));
    // A part read of a row goes with the row: after Advance, the same column reads the next row's value.
    s.Advance(2);
    var part = new byte[100];
    Assert.That(s.ReadBytes(1, 50, part), Is.EqualTo(100));
    Assert.That(part, Is.EqualTo(blobs[4].AsSpan(50, 100).ToArray()));
    s.Advance(2);
    Assert.That(s.ReadBytes(1, 50, part), Is.EqualTo(100));
    Assert.That(part, Is.EqualTo(blobs[6].AsSpan(50, 100).ToArray()));
    Assert.That(s.GetChunkColumn(1).IsOutOfRow(0), Is.True, "a part read leaves the value a reference");
    // The rest read both ways agree.
    var view = s.GetChunkColumn(1);
    var rest = new byte[view.Count][];
    for (var i = 0; i < view.Count; ++i)
      rest[i] = view.IsNull(i) ? null : view.GetBytes(i).ToArray();
    for (var i = 0; i < rest.Length; ++i)
    {
      if (i > 0)
        Assert.That(s.Step(), Is.True);
      Assert.That(rest[i], Is.EqualTo(blobs[6 + i]));
      Assert.That(s.GetBlob(1), Is.EqualTo(blobs[6 + i]));
    }
    Assert.That(s.Step(), Is.False);
  }

  [Test]
  public void AnInterruptStopsTheNextChunkNotAdvance()
  {
    using var s = Session.Prepare("SELECT value FROM generate_series(1, 100000000)");
    Assert.That(s.Step(), Is.True);
    var rows = s.ChunkRows;
    Session.Interrupt();
    // The rows of the chunk at hand are there: an interrupt is checked when the next chunk is fetched.
    s.Advance(rows - 1);
    Assert.That(s.GetInt64(0), Is.EqualTo(rows));
    var e = Assert.Throws<ZoneTreeSqlException>(() => s.Step());
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Interrupt));
    Assert.That(s.ChunkRows, Is.Zero);
  }

  [Test]
  public async Task ChunksReadAfterStepAsync()
  {
    CreateTypes();
    using var s = Session.Prepare("SELECT id, s FROM t");
    var total = 0L;
    var rows = 0;
    while (await s.StepAsync())
    {
      var n = s.ChunkRows;
      var ids = s.GetChunkColumn(0).Int64s;
      for (var i = 0; i < n; ++i)
        total += ids[i];
      rows += n;
      s.Advance(n - 1);
    }
    Assert.That(rows, Is.EqualTo(Rows));
    Assert.That(total, Is.EqualTo((long)Rows * (Rows + 1) / 2));
  }
}
