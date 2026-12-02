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
