namespace ZoneTree.Sql.UnitTests.Sql;

/// <summary>
/// JSON functions, against results from SQLite 3.53. Values extracted to SQL are TEXT
/// here (docs/differences.md): SQLite's 1, 1.5 and NULL read "1", "1.5" and NULL.
/// </summary>
/// <remarks>Runs on an in-memory database and on a single-file database.</remarks>
[TestFixture("memory")]
[TestFixture("single-file")]
public sealed class JsonTests : SqlTestBase
{
  public JsonTests(string storage)
      : base(storage)
  {
  }

  [Test]
  public void Normalizes()
  {
    Assert.That(Query("SELECT json(' { \"a\" : [1, 2.50, \"x\", true, null] } ')"), Is.EqualTo("{\"a\":[1,2.50,\"x\",true,null]}"));
    Assert.That(Query("SELECT json('\"\\u00e9<>&\"'), json_quote('é<>/'), json('1e2'), json('-0.0'), json(' 12 ')"),
        Is.EqualTo("\"é<>&\"|\"é<>/\"|1e2|-0.0|12"));
    Assert.That(() => Query("SELECT json('{a:1}')"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void Modifies()
  {
    Assert.That(Query("SELECT json_set('{}','$.a.b',1), json_insert('{\"a\":1}','$.a',2,'$.b',3), json_replace('{\"a\":1}','$.a',2,'$.b',3)"),
        Is.EqualTo("{\"a\":{\"b\":1}}|{\"a\":1,\"b\":3}|{\"a\":2}"));
    Assert.That(Query("SELECT json_set('[1,2]','$[#]',3), json_set('[1,2]','$[#-1]',9), json_remove('[1,2,3]','$[1]'), json_remove('{\"a\":1,\"b\":2}','$.a')"),
        Is.EqualTo("[1,2,3]|[1,9]|[1,3]|{\"b\":2}"));
    Assert.That(Query("SELECT json_set('{\"a\":1}','$.a',json('[2]')), json_set('{\"a\":1}','$.a','[2]')"),
        Is.EqualTo("{\"a\":[2]}|{\"a\":\"[2]\"}"));
    Assert.That(Query("SELECT json_patch('{\"a\":1,\"b\":{\"c\":2}}','{\"a\":null,\"b\":{\"d\":3},\"e\":4}')"),
        Is.EqualTo("{\"b\":{\"c\":2,\"d\":3},\"e\":4}"));
  }

  [Test]
  public void Extracts()
  {
    Assert.That(Query("SELECT json_extract('{\"a\":{\"b\":[1,2]}}','$.a.b'), json_extract('{\"a\":\"x\"}','$.a'), json_extract('{\"a\":true}','$.a'), " +
        "json_extract('{\"a\":1.50}','$.a'), json_extract('{\"a\":1}','$.a','$.b')"),
        Is.EqualTo("[1,2]|x|1|1.5|[1,null]"));
    Assert.That(Query("SELECT '{\"a\":\"x\"}' -> '$.a', '{\"a\":\"x\"}' ->> '$.a', '{\"a\":\"x\"}' -> 'a', '[1,2,3]' -> 1, '[1,2,3]' ->> -1, " +
        "'{\"a\":null}' -> '$.a', '{\"a\":null}' ->> '$.a', '{\"a\":1}' -> '$.b'"),
        Is.EqualTo("\"x\"|x|\"x\"|2|3|null|NULL|NULL"));
    Assert.That(Query("SELECT json_extract('{\"a b\":1}','$.\"a b\"'), CAST('{\"n\":41}' ->> 'n' AS INTEGER) + 1"), Is.EqualTo("1|42"));
    Assert.That(() => Query("SELECT json_extract('{}', 'a')"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void Builds()
  {
    Assert.That(Query("SELECT json_array(1, 2.0, 'x', null, json('[1]'), '[1]'), json_object('a', 1, 'b', json_array(2)), json_quote('a\"b'), json_quote(3.0), json_quote(null)"),
        Is.EqualTo("[1,2.0,\"x\",null,[1],\"[1]\"]|{\"a\":1,\"b\":[2]}|\"a\\\"b\"|3.0|null"));
    Assert.That(() => Query("SELECT json_object('a')"), Throws.TypeOf<ZoneTreeSqlException>());
  }

  [Test]
  public void Inspects()
  {
    Assert.That(Query("SELECT json_type('{\"a\":[1,2.5,\"x\",true,null,{}]}'), json_type('[1,2.5]','$[1]'), json_type('[1]','$[5]'), " +
        "json_array_length('[1,2,3]'), json_array_length('{\"a\":[1]}','$.a'), json_array_length('{}')"),
        Is.EqualTo("object|real|NULL|3|1|0"));
    Assert.That(Query("SELECT json_valid('{\"a\":1}'), json_valid('{a:1}'), json_valid('x'), json_error_position('{\"a\":1'), json_error_position('[1]')"),
        Is.EqualTo("1|0|0|7|0"));
  }

  /// <summary>
  /// A value of another type than TEXT is read as JSON in its text, as SQLite reads a number: 214 is the
  /// number 214, and the text of a DATE or a UUID is malformed JSON. A BLOB is not JSON.
  /// </summary>
  [Test]
  public void ReadsAValueOfAnotherTypeInItsText()
  {
    Assert.That(Query("SELECT json_extract(214, '$.a'), json_extract(214, '$'), json(214), json_type(214), json_type(1.5), json_valid(214), " +
        "json_valid(1.5), json_error_position(214), json_array_length(214), json_set(7, '$', 8)"),
        Is.EqualTo("NULL|214|214|integer|real|1|1|0|0|8"));
    Assert.That(Query("SELECT key, value, type FROM json_each(214)"), Is.EqualTo("NULL|214|integer"));
    var values = new (object Value, string Extracted)[]
    {
      (214L, "214"), (2.5, "2.5"), (1.50m, "1.5"), (true, "1"), (new DateOnly(2024, 2, 29), null), (new TimeOnly(12, 0), null),
      (new DateTime(2024, 2, 29), null), (Guid.Parse("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11"), null), (new byte[] { 0x31 }, "BLOB"),
    };
    foreach (var (value, extracted) in values)
    {
      var name = $"{value.GetType().Name} {value}";
      if (extracted == null)
      {
        Assert.That(() => Query("SELECT json_extract(?1, '$')", value), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("malformed JSON"), name);
        Assert.That(Query("SELECT json_valid(?1)", value), Is.EqualTo("0"), name);
        Assert.That(Query("SELECT json_error_position(?1) > 0", value), Is.EqualTo("1"), name);
      }
      else if (extracted == "BLOB")
        Assert.That(() => Query("SELECT json_extract(?1, '$')", value), Throws.TypeOf<ZoneTreeSqlException>().With.Message.EqualTo("JSON cannot hold BLOB values"), name);
      else
      {
        Assert.That(Query("SELECT json_extract(?1, '$'), json_valid(?1), json_error_position(?1)", value), Is.EqualTo($"{extracted}|1|0"), name);
        Assert.That(Query("SELECT value FROM json_each(?1)", value), Is.EqualTo(extracted), name);
      }
    }
  }

  /// <summary>A NULL document or a NULL path makes json_extract NULL, as in SQLite, with one path or more.</summary>
  [Test]
  public void JsonExtractOfNullIsNull()
  {
    foreach (var sql in new[]
    {
      "SELECT json_extract(NULL, '$.a')", "SELECT json_extract(NULL, '$.a', '$.b')", "SELECT json_extract('{\"a\":1}', NULL)",
      "SELECT json_extract('{\"a\":1}', '$.a', NULL)", "SELECT json_extract('{\"a\":1}', NULL, '$.a')",
    })
    {
      Assert.That(Query(sql), Is.EqualTo("NULL"), sql);
    }
    Assert.That(Query("SELECT json_extract('{\"a\":1,\"b\":2}', '$.a', '$.b')"), Is.EqualTo("[1,2]"));
  }

  /// <summary>
  /// JSON text is UTF-8: TEXT whose bytes are not, as SqlValue.Text and BindUtf8 take them unchecked, is
  /// malformed JSON, wherever the bytes are; json_error_position counts the characters before the first.
  /// </summary>
  [Test]
  public void TextThatIsNotUtf8IsMalformed()
  {
    var key = Types.SqlValue.Text([.. "{\""u8, 0x89, .. "\":1}"u8]);
    var value = Types.SqlValue.Text([.. "{\"a\":[1,\"é"u8, 0xC3, .. "\"]}"u8]);
    foreach (var sql in new[]
    {
      "SELECT json_extract(?1, '$.a')", "SELECT json_extract(?1, '$')", "SELECT json_extract(?1, '$.a[1]')", "SELECT json(?1)",
      "SELECT json_type(?1, '$.a')", "SELECT ?1 ->> '$.a'", "SELECT json_set(?1, '$.b', 2)", "SELECT json_remove(?1, '$.a')",
      "SELECT json_patch(?1, '{}')", "SELECT json_array_length(?1)", "SELECT value FROM json_each(?1)", "SELECT key FROM json_tree(?1)",
    })
    {
      foreach (var text in new[] { key, value })
      {
        using var s = Session.Prepare(sql);
        s.Bind(1, text);
        var e = Assert.Throws<ZoneTreeSqlException>(() => s.Step(), sql);
        Assert.That(e.Message, Is.EqualTo("malformed JSON"), sql);
      }
    }
    using var check = Session.Prepare("SELECT json_valid(?1) || '|' || json_error_position(?1)");
    foreach (var (text, result) in new[] { (key, "0|3"), (value, "0|11") })
    {
      check.Bind(1, text);
      Assert.That(check.Step(), Is.True);
      Assert.That(check.GetString(0), Is.EqualTo(result));
    }
  }

  [Test]
  public void Aggregates()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, k TEXT, x INTEGER)");
    Exec("INSERT INTO t VALUES (1, 'a', 1), (2, 'b', 2)");
    Assert.That(Query("SELECT json_group_array(x), json_group_object(k, x) FROM t"), Is.EqualTo("[1,2]|{\"a\":1,\"b\":2}"));
    Assert.That(Query("SELECT json_group_array(json_object('id', id)) FROM t"), Is.EqualTo("[{\"id\":1},{\"id\":2}]"));
    Assert.That(Query("SELECT json_group_array(x) FROM t WHERE x > 5"), Is.EqualTo("[]"));
  }

  [Test]
  public void FoldedJsonAndOrdinaryTextCannotShareAggregateState()
  {
    Assert.That(Query("SELECT json_group_array(json('[1]')), json_group_array('[1]')"),
        Is.EqualTo("""[[1]]|["[1]"]"""));
    Assert.That(Query("SELECT json_group_array('[1]'), json_group_array(json('[1]'))"),
        Is.EqualTo("""["[1]"]|[[1]]"""));
    Assert.That(Query("""
        SELECT json_group_array(json_array(value,json('[1]')) ORDER BY value DESC),
               json_group_array(json_array(value,'[1]') ORDER BY value DESC)
        FROM generate_series(1,2)
        """), Is.EqualTo("""[[2,[1]],[1,[1]]]|[[2,"[1]"],[1,"[1]"]]"""));
  }

  [Test]
  public void NestedAndWindowAggregatesEmbedJsonValues()
  {
    Assert.That(Query("SELECT json_object('a',json_group_array(value)) FROM generate_series(1,2)"),
        Is.EqualTo("""{"a":[1,2]}"""));
    Assert.That(Query("""
        SELECT json_array(json_group_array(json_array(value)) OVER w),
               json_group_object(value,json_object('n',value)) OVER w
        FROM generate_series(1,2) WINDOW w AS (ORDER BY value) ORDER BY value
        """), Is.EqualTo("""
        [[[1]]]|{"1":{"n":1}}
        [[[1],[2]]]|{"1":{"n":1},"2":{"n":2}}
        """));
    Assert.That(Query("""
        SELECT json_array((SELECT json_group_array(1))),
               json_array((SELECT json_array(1) LIMIT 1)),
               json_array((SELECT CASE WHEN 1 THEN json_array(1) ELSE '[2]' END))
        """), Is.EqualTo("[[1]]|[[1]]|[[1]]"));
    Assert.That(Query("SELECT json_array(j) FROM (SELECT json_group_array(1) AS j)"),
        Is.EqualTo("""["[1]"]"""));
  }

  [Test]
  public void ConditionalJsonArgumentsKeepTheSelectedValueKind()
  {
    Exec("CREATE TABLE t(id INTEGER PRIMARY KEY, label TEXT); INSERT INTO t VALUES (1,NULL),(2,'[2]'),(3,'')");
    Assert.That(Query("""
        SELECT json_group_array(CASE WHEN id=1 THEN json_array(id) ELSE label END ORDER BY id),
               json_group_array(coalesce(label,json_array(id)) ORDER BY id DESC),
               json_group_array(iif(id=2,label,json_array(id))) FILTER(WHERE id<3)
        FROM t
        """), Is.EqualTo("""[[1],"[2]",""]|["","[2]",[1]]|[[1],"[2]"]"""));
    Assert.That(Query("""
        SELECT json_object('k',ifnull(label,json_array(id))),
               json_set('{}','$.v',CASE WHEN id=1 THEN json('[1]') ELSE label END),
               json_quote(CASE WHEN id=3 THEN NULL ELSE coalesce(label,json_array(id)) END)
        FROM t ORDER BY id
        """), Is.EqualTo("""
        {"k":[1]}|{"v":[1]}|[1]
        {"k":"[2]"}|{"v":"[2]"}|"[2]"
        {"k":""}|{"v":""}|null
        """));
    Assert.That(Query("""
        SELECT json_array(CASE WHEN 1 THEN json_array(1) ELSE '[2]' END),
               json_array(CASE WHEN 0 THEN json('invalid') ELSE '[2]' END),
               json_array(coalesce(NULL,json_array(1),json_array(2)))
        """), Is.EqualTo("""[[1]]|["[2]"]|[[1]]"""));
  }

  [Test]
  public void DistinctComparesUnquotedTextAndKeepsTheFirstJsonKind()
  {
    Assert.That(Query("""
        SELECT json_group_array(DISTINCT CASE WHEN value=1 THEN json('[1]') ELSE '[1]' END),
               json_group_array(DISTINCT CASE WHEN value=2 THEN json('[1]') ELSE '[1]' END),
               json_group_array(DISTINCT CASE WHEN value=1 THEN json('[1]') ELSE '[1]' END ORDER BY value)
        FROM generate_series(1,2)
        """), Is.EqualTo("""[[1]]|["[1]"]|[[1]]"""));
  }

  [Test]
  public void EachAndTree()
  {
    Assert.That(Query("SELECT key, value, type, atom, fullkey, path FROM json_each('{\"a\":1,\"b\":[2,3],\"c\":\"x\"}')"),
        Is.EqualTo("a|1|integer|1|$.a|$\nb|[2,3]|array|NULL|$.b|$\nc|x|text|x|$.c|$"));
    Assert.That(Query("SELECT key, value, type, atom, fullkey, path FROM json_tree('{\"a\":[1,{\"b\":2}]}')"),
        Is.EqualTo("NULL|{\"a\":[1,{\"b\":2}]}|object|NULL|$|$\na|[1,{\"b\":2}]|array|NULL|$.a|$\n0|1|integer|1|$.a[0]|$.a\n" +
            "1|{\"b\":2}|object|NULL|$.a[1]|$.a\nb|2|integer|2|$.a[1].b|$.a[1]"));
    Assert.That(Query("SELECT value FROM json_each('{\"a\":{\"b\":[7,8]}}', '$.a.b') WHERE value <> '7'"), Is.EqualTo("8"));
  }

  [Test]
  public void LateralTableFunctions()
  {
    Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, d TEXT)");
    Exec("INSERT INTO t VALUES (1, '[1,2]'), (2, '[]'), (3, '{\"x\":5}')");
    Assert.That(Query("SELECT t.id, j.value FROM t, json_each(t.d) AS j ORDER BY t.id, j.key"), Is.EqualTo("1|1\n1|2\n3|5"));
    Assert.That(Query("SELECT t.id, j.value FROM t LEFT JOIN json_each(t.d) AS j ORDER BY t.id, j.key"), Is.EqualTo("1|1\n1|2\n2|NULL\n3|5"));
    Assert.That(Query("SELECT t.id, j.key FROM t, json_each(t.d) j WHERE j.value = '2' AND t.id < 3"), Is.EqualTo("1|1"));
    Assert.That(Query("SELECT t.id, s.value FROM t, generate_series(1, t.id) s WHERE t.id <> 2 ORDER BY 1, 2"), Is.EqualTo("1|1\n3|1\n3|2\n3|3"));
    Assert.That(Query("SELECT (SELECT count(*) FROM json_each(t.d)) FROM t ORDER BY id"), Is.EqualTo("2\n0\n1"));
  }
}
