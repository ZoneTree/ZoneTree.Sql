using System.Diagnostics;
using System.Globalization;
using System.Text;
using SQLitePCL;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Benchmarks;

/// <summary>
/// TPC-H-derived workload A5 (docs/plan.md): an in-house generator that follows the
/// specification's cardinalities and value distributions, and its 22 queries with the
/// validation parameters. Results are TPC-H-derived, not TPC-H.
/// </summary>
/// <remarks>
/// Both engines run the same SQL: money is REAL, dates are 'YYYY-MM-DD' text, the view of
/// Q15 is a CTE, and date arithmetic is folded into literals. Both get primary keys and
/// indexes on the foreign keys the correlated subqueries probe.
/// </remarks>
public static class Tpch
{
  public static readonly string[] Schema =
  [
    "CREATE TABLE region (r_regionkey INTEGER PRIMARY KEY, r_name TEXT NOT NULL, r_comment TEXT NOT NULL)",
    "CREATE TABLE nation (n_nationkey INTEGER PRIMARY KEY, n_name TEXT NOT NULL, n_regionkey INTEGER NOT NULL, n_comment TEXT NOT NULL)",
    "CREATE TABLE supplier (s_suppkey INTEGER PRIMARY KEY, s_name TEXT NOT NULL, s_address TEXT NOT NULL, s_nationkey INTEGER NOT NULL, " +
        "s_phone TEXT NOT NULL, s_acctbal REAL NOT NULL, s_comment TEXT NOT NULL)",
    "CREATE TABLE part (p_partkey INTEGER PRIMARY KEY, p_name TEXT NOT NULL, p_mfgr TEXT NOT NULL, p_brand TEXT NOT NULL, p_type TEXT NOT NULL, " +
        "p_size INTEGER NOT NULL, p_container TEXT NOT NULL, p_retailprice REAL NOT NULL, p_comment TEXT NOT NULL)",
    "CREATE TABLE partsupp (ps_partkey INTEGER NOT NULL, ps_suppkey INTEGER NOT NULL, ps_availqty INTEGER NOT NULL, ps_supplycost REAL NOT NULL, " +
        "ps_comment TEXT NOT NULL, PRIMARY KEY (ps_partkey, ps_suppkey))",
    "CREATE TABLE customer (c_custkey INTEGER PRIMARY KEY, c_name TEXT NOT NULL, c_address TEXT NOT NULL, c_nationkey INTEGER NOT NULL, " +
        "c_phone TEXT NOT NULL, c_acctbal REAL NOT NULL, c_mktsegment TEXT NOT NULL, c_comment TEXT NOT NULL)",
    "CREATE TABLE orders (o_orderkey INTEGER PRIMARY KEY, o_custkey INTEGER NOT NULL, o_orderstatus TEXT NOT NULL, o_totalprice REAL NOT NULL, " +
        "o_orderdate TEXT NOT NULL, o_orderpriority TEXT NOT NULL, o_clerk TEXT NOT NULL, o_shippriority INTEGER NOT NULL, o_comment TEXT NOT NULL)",
    "CREATE TABLE lineitem (l_orderkey INTEGER NOT NULL, l_partkey INTEGER NOT NULL, l_suppkey INTEGER NOT NULL, l_linenumber INTEGER NOT NULL, " +
        "l_quantity INTEGER NOT NULL, l_extendedprice REAL NOT NULL, l_discount REAL NOT NULL, l_tax REAL NOT NULL, l_returnflag TEXT NOT NULL, " +
        "l_linestatus TEXT NOT NULL, l_shipdate TEXT NOT NULL, l_commitdate TEXT NOT NULL, l_receiptdate TEXT NOT NULL, " +
        "l_shipinstruct TEXT NOT NULL, l_shipmode TEXT NOT NULL, l_comment TEXT NOT NULL, PRIMARY KEY (l_orderkey, l_linenumber))",
  ];

  public static readonly string[] Indexes =
  [
    "CREATE INDEX lineitem_part_supplier ON lineitem (l_partkey, l_suppkey)",
    "CREATE INDEX orders_customer ON orders (o_custkey)",
    "CREATE INDEX partsupp_supplier ON partsupp (ps_suppkey)",
  ];

  static readonly (string Table, int Columns)[] Tables =
  [
    ("region", 3), ("nation", 4), ("supplier", 7), ("part", 9), ("partsupp", 5), ("customer", 8), ("orders", 9), ("lineitem", 16),
  ];

  public static string[] Queries(double scale) =>
  [
    // Q1
    "SELECT l_returnflag, l_linestatus, sum(l_quantity) AS sum_qty, sum(l_extendedprice) AS sum_base_price, " +
    "sum(l_extendedprice * (1 - l_discount)) AS sum_disc_price, sum(l_extendedprice * (1 - l_discount) * (1 + l_tax)) AS sum_charge, " +
    "avg(l_quantity) AS avg_qty, avg(l_extendedprice) AS avg_price, avg(l_discount) AS avg_disc, count(*) AS count_order " +
    "FROM lineitem WHERE l_shipdate <= '1998-09-02' GROUP BY l_returnflag, l_linestatus ORDER BY l_returnflag, l_linestatus",
    // Q2
    "SELECT s_acctbal, s_name, n_name, p_partkey, p_mfgr, s_address, s_phone, s_comment FROM part, supplier, partsupp, nation, region " +
    "WHERE p_partkey = ps_partkey AND s_suppkey = ps_suppkey AND p_size = 15 AND p_type LIKE '%BRASS' AND s_nationkey = n_nationkey " +
    "AND n_regionkey = r_regionkey AND r_name = 'EUROPE' AND ps_supplycost = (SELECT min(ps_supplycost) FROM partsupp, supplier, nation, region " +
    "WHERE p_partkey = ps_partkey AND s_suppkey = ps_suppkey AND s_nationkey = n_nationkey AND n_regionkey = r_regionkey AND r_name = 'EUROPE') " +
    "ORDER BY s_acctbal DESC, n_name, s_name, p_partkey LIMIT 100",
    // Q3
    "SELECT l_orderkey, sum(l_extendedprice * (1 - l_discount)) AS revenue, o_orderdate, o_shippriority FROM customer, orders, lineitem " +
    "WHERE c_mktsegment = 'BUILDING' AND c_custkey = o_custkey AND l_orderkey = o_orderkey AND o_orderdate < '1995-03-15' AND l_shipdate > '1995-03-15' " +
    "GROUP BY l_orderkey, o_orderdate, o_shippriority ORDER BY revenue DESC, o_orderdate LIMIT 10",
    // Q4
    "SELECT o_orderpriority, count(*) AS order_count FROM orders WHERE o_orderdate >= '1993-07-01' AND o_orderdate < '1993-10-01' " +
    "AND EXISTS (SELECT * FROM lineitem WHERE l_orderkey = o_orderkey AND l_commitdate < l_receiptdate) GROUP BY o_orderpriority ORDER BY o_orderpriority",
    // Q5
    "SELECT n_name, sum(l_extendedprice * (1 - l_discount)) AS revenue FROM customer, orders, lineitem, supplier, nation, region " +
    "WHERE c_custkey = o_custkey AND l_orderkey = o_orderkey AND l_suppkey = s_suppkey AND c_nationkey = s_nationkey AND s_nationkey = n_nationkey " +
    "AND n_regionkey = r_regionkey AND r_name = 'ASIA' AND o_orderdate >= '1994-01-01' AND o_orderdate < '1995-01-01' GROUP BY n_name ORDER BY revenue DESC",
    // Q6
    "SELECT sum(l_extendedprice * l_discount) AS revenue FROM lineitem WHERE l_shipdate >= '1994-01-01' AND l_shipdate < '1995-01-01' " +
    "AND l_discount BETWEEN 0.05 AND 0.07 AND l_quantity < 24",
    // Q7
    "SELECT supp_nation, cust_nation, l_year, sum(volume) AS revenue FROM (SELECT n1.n_name AS supp_nation, n2.n_name AS cust_nation, " +
    "substr(l_shipdate, 1, 4) AS l_year, l_extendedprice * (1 - l_discount) AS volume FROM supplier, lineitem, orders, customer, nation n1, nation n2 " +
    "WHERE s_suppkey = l_suppkey AND o_orderkey = l_orderkey AND c_custkey = o_custkey AND s_nationkey = n1.n_nationkey AND c_nationkey = n2.n_nationkey " +
    "AND ((n1.n_name = 'FRANCE' AND n2.n_name = 'GERMANY') OR (n1.n_name = 'GERMANY' AND n2.n_name = 'FRANCE')) " +
    "AND l_shipdate BETWEEN '1995-01-01' AND '1996-12-31') AS shipping GROUP BY supp_nation, cust_nation, l_year ORDER BY supp_nation, cust_nation, l_year",
    // Q8
    "SELECT o_year, sum(CASE WHEN nation = 'BRAZIL' THEN volume ELSE 0 END) / sum(volume) AS mkt_share FROM (SELECT substr(o_orderdate, 1, 4) AS o_year, " +
    "l_extendedprice * (1 - l_discount) AS volume, n2.n_name AS nation FROM part, supplier, lineitem, orders, customer, nation n1, nation n2, region " +
    "WHERE p_partkey = l_partkey AND s_suppkey = l_suppkey AND l_orderkey = o_orderkey AND o_custkey = c_custkey AND c_nationkey = n1.n_nationkey " +
    "AND n1.n_regionkey = r_regionkey AND r_name = 'AMERICA' AND s_nationkey = n2.n_nationkey AND o_orderdate BETWEEN '1995-01-01' AND '1996-12-31' " +
    "AND p_type = 'ECONOMY ANODIZED STEEL') AS all_nations GROUP BY o_year ORDER BY o_year",
    // Q9
    "SELECT nation, o_year, sum(amount) AS sum_profit FROM (SELECT n_name AS nation, substr(o_orderdate, 1, 4) AS o_year, " +
    "l_extendedprice * (1 - l_discount) - ps_supplycost * l_quantity AS amount FROM part, supplier, lineitem, partsupp, orders, nation " +
    "WHERE s_suppkey = l_suppkey AND ps_suppkey = l_suppkey AND ps_partkey = l_partkey AND p_partkey = l_partkey AND o_orderkey = l_orderkey " +
    "AND s_nationkey = n_nationkey AND p_name LIKE '%green%') AS profit GROUP BY nation, o_year ORDER BY nation, o_year DESC",
    // Q10
    "SELECT c_custkey, c_name, sum(l_extendedprice * (1 - l_discount)) AS revenue, c_acctbal, n_name, c_address, c_phone, c_comment " +
    "FROM customer, orders, lineitem, nation WHERE c_custkey = o_custkey AND l_orderkey = o_orderkey AND o_orderdate >= '1993-10-01' " +
    "AND o_orderdate < '1994-01-01' AND l_returnflag = 'R' AND c_nationkey = n_nationkey " +
    "GROUP BY c_custkey, c_name, c_acctbal, c_phone, n_name, c_address, c_comment ORDER BY revenue DESC LIMIT 20",
    // Q11
    "SELECT ps_partkey, sum(ps_supplycost * ps_availqty) AS value FROM partsupp, supplier, nation " +
    "WHERE ps_suppkey = s_suppkey AND s_nationkey = n_nationkey AND n_name = 'GERMANY' GROUP BY ps_partkey " +
    "HAVING sum(ps_supplycost * ps_availqty) > (SELECT sum(ps_supplycost * ps_availqty) * " + (0.0001 / scale).ToString("R", CultureInfo.InvariantCulture) +
    " FROM partsupp, supplier, nation WHERE ps_suppkey = s_suppkey AND s_nationkey = n_nationkey AND n_name = 'GERMANY') ORDER BY value DESC",
    // Q12
    "SELECT l_shipmode, sum(CASE WHEN o_orderpriority = '1-URGENT' OR o_orderpriority = '2-HIGH' THEN 1 ELSE 0 END) AS high_line_count, " +
    "sum(CASE WHEN o_orderpriority <> '1-URGENT' AND o_orderpriority <> '2-HIGH' THEN 1 ELSE 0 END) AS low_line_count FROM orders, lineitem " +
    "WHERE o_orderkey = l_orderkey AND l_shipmode IN ('MAIL', 'SHIP') AND l_commitdate < l_receiptdate AND l_shipdate < l_commitdate " +
    "AND l_receiptdate >= '1994-01-01' AND l_receiptdate < '1995-01-01' GROUP BY l_shipmode ORDER BY l_shipmode",
    // Q13
    "SELECT c_count, count(*) AS custdist FROM (SELECT c_custkey, count(o_orderkey) AS c_count FROM customer LEFT OUTER JOIN orders " +
    "ON c_custkey = o_custkey AND o_comment NOT LIKE '%special%requests%' GROUP BY c_custkey) AS c_orders GROUP BY c_count ORDER BY custdist DESC, c_count DESC",
    // Q14
    "SELECT 100.00 * sum(CASE WHEN p_type LIKE 'PROMO%' THEN l_extendedprice * (1 - l_discount) ELSE 0 END) / sum(l_extendedprice * (1 - l_discount)) " +
    "AS promo_revenue FROM lineitem, part WHERE l_partkey = p_partkey AND l_shipdate >= '1995-09-01' AND l_shipdate < '1995-10-01'",
    // Q15
    "WITH revenue AS (SELECT l_suppkey AS supplier_no, sum(l_extendedprice * (1 - l_discount)) AS total_revenue FROM lineitem " +
    "WHERE l_shipdate >= '1996-01-01' AND l_shipdate < '1996-04-01' GROUP BY l_suppkey) SELECT s_suppkey, s_name, s_address, s_phone, total_revenue " +
    "FROM supplier, revenue WHERE s_suppkey = supplier_no AND total_revenue = (SELECT max(total_revenue) FROM revenue) ORDER BY s_suppkey",
    // Q16
    "SELECT p_brand, p_type, p_size, count(DISTINCT ps_suppkey) AS supplier_cnt FROM partsupp, part WHERE p_partkey = ps_partkey " +
    "AND p_brand <> 'Brand#45' AND p_type NOT LIKE 'MEDIUM POLISHED%' AND p_size IN (49, 14, 23, 45, 19, 3, 36, 9) " +
    "AND ps_suppkey NOT IN (SELECT s_suppkey FROM supplier WHERE s_comment LIKE '%Customer%Complaints%') " +
    "GROUP BY p_brand, p_type, p_size ORDER BY supplier_cnt DESC, p_brand, p_type, p_size",
    // Q17
    "SELECT sum(l_extendedprice) / 7.0 AS avg_yearly FROM lineitem, part WHERE p_partkey = l_partkey AND p_brand = 'Brand#23' " +
    "AND p_container = 'MED BOX' AND l_quantity < (SELECT 0.2 * avg(l_quantity) FROM lineitem WHERE l_partkey = p_partkey)",
    // Q18
    "SELECT c_name, c_custkey, o_orderkey, o_orderdate, o_totalprice, sum(l_quantity) FROM customer, orders, lineitem " +
    "WHERE o_orderkey IN (SELECT l_orderkey FROM lineitem GROUP BY l_orderkey HAVING sum(l_quantity) > 300) AND c_custkey = o_custkey " +
    "AND o_orderkey = l_orderkey GROUP BY c_name, c_custkey, o_orderkey, o_orderdate, o_totalprice ORDER BY o_totalprice DESC, o_orderdate LIMIT 100",
    // Q19
    "SELECT sum(l_extendedprice * (1 - l_discount)) AS revenue FROM lineitem, part " +
    "WHERE (p_partkey = l_partkey AND p_brand = 'Brand#12' AND p_container IN ('SM CASE', 'SM BOX', 'SM PACK', 'SM PKG') AND l_quantity >= 1 " +
    "AND l_quantity <= 11 AND p_size BETWEEN 1 AND 5 AND l_shipmode IN ('AIR', 'AIR REG') AND l_shipinstruct = 'DELIVER IN PERSON') " +
    "OR (p_partkey = l_partkey AND p_brand = 'Brand#23' AND p_container IN ('MED BAG', 'MED BOX', 'MED PKG', 'MED PACK') AND l_quantity >= 10 " +
    "AND l_quantity <= 20 AND p_size BETWEEN 1 AND 10 AND l_shipmode IN ('AIR', 'AIR REG') AND l_shipinstruct = 'DELIVER IN PERSON') " +
    "OR (p_partkey = l_partkey AND p_brand = 'Brand#34' AND p_container IN ('LG CASE', 'LG BOX', 'LG PACK', 'LG PKG') AND l_quantity >= 20 " +
    "AND l_quantity <= 30 AND p_size BETWEEN 1 AND 15 AND l_shipmode IN ('AIR', 'AIR REG') AND l_shipinstruct = 'DELIVER IN PERSON')",
    // Q20
    "SELECT s_name, s_address FROM supplier, nation WHERE s_suppkey IN (SELECT ps_suppkey FROM partsupp WHERE ps_partkey IN " +
    "(SELECT p_partkey FROM part WHERE p_name LIKE 'forest%') AND ps_availqty > (SELECT 0.5 * sum(l_quantity) FROM lineitem " +
    "WHERE l_partkey = ps_partkey AND l_suppkey = ps_suppkey AND l_shipdate >= '1994-01-01' AND l_shipdate < '1995-01-01')) " +
    "AND s_nationkey = n_nationkey AND n_name = 'CANADA' ORDER BY s_name",
    // Q21
    "SELECT s_name, count(*) AS numwait FROM supplier, lineitem l1, orders, nation WHERE s_suppkey = l1.l_suppkey AND o_orderkey = l1.l_orderkey " +
    "AND o_orderstatus = 'F' AND l1.l_receiptdate > l1.l_commitdate AND EXISTS (SELECT * FROM lineitem l2 WHERE l2.l_orderkey = l1.l_orderkey " +
    "AND l2.l_suppkey <> l1.l_suppkey) AND NOT EXISTS (SELECT * FROM lineitem l3 WHERE l3.l_orderkey = l1.l_orderkey AND l3.l_suppkey <> l1.l_suppkey " +
    "AND l3.l_receiptdate > l3.l_commitdate) AND s_nationkey = n_nationkey AND n_name = 'SAUDI ARABIA' GROUP BY s_name ORDER BY numwait DESC, s_name LIMIT 100",
    // Q22
    "SELECT cntrycode, count(*) AS numcust, sum(c_acctbal) AS totacctbal FROM (SELECT substr(c_phone, 1, 2) AS cntrycode, c_acctbal FROM customer " +
    "WHERE substr(c_phone, 1, 2) IN ('13', '31', '23', '29', '30', '18', '17') AND c_acctbal > (SELECT avg(c_acctbal) FROM customer " +
    "WHERE c_acctbal > 0.00 AND substr(c_phone, 1, 2) IN ('13', '31', '23', '29', '30', '18', '17')) " +
    "AND NOT EXISTS (SELECT * FROM orders WHERE o_custkey = c_custkey)) AS custsale GROUP BY cntrycode ORDER BY cntrycode",
  ];

  /// <summary>Deterministic data at a scale factor: rows per table, in key order.</summary>
  public sealed class Generator(double scale)
  {
    static readonly string[] Regions = ["AFRICA", "AMERICA", "ASIA", "EUROPE", "MIDDLE EAST"];

    static readonly (string Name, int Region)[] Nations =
    [
      ("ALGERIA", 0), ("ARGENTINA", 1), ("BRAZIL", 1), ("CANADA", 1), ("EGYPT", 4), ("ETHIOPIA", 0), ("FRANCE", 3), ("GERMANY", 3),
      ("INDIA", 2), ("INDONESIA", 2), ("IRAN", 4), ("IRAQ", 4), ("JAPAN", 2), ("JORDAN", 4), ("KENYA", 0), ("MOROCCO", 0),
      ("MOZAMBIQUE", 0), ("PERU", 1), ("CHINA", 2), ("ROMANIA", 3), ("SAUDI ARABIA", 4), ("VIETNAM", 2), ("RUSSIA", 3),
      ("UNITED KINGDOM", 3), ("UNITED STATES", 1),
    ];

    static readonly string[] Colors =
    [
      "almond", "antique", "aquamarine", "azure", "beige", "bisque", "black", "blanched", "blue", "blush", "brown", "burlywood",
      "burnished", "chartreuse", "chiffon", "chocolate", "coral", "cornflower", "cornsilk", "cream", "cyan", "dark", "deep", "dim",
      "dodger", "drab", "firebrick", "floral", "forest", "frosted", "gainsboro", "ghost", "goldenrod", "green", "grey", "honeydew",
      "hot", "indian", "ivory", "khaki", "lace", "lavender", "lawn", "lemon", "light", "lime", "linen", "magenta", "maroon", "medium",
      "metallic", "midnight", "mint", "misty", "moccasin", "navajo", "navy", "olive", "orange", "orchid", "pale", "papaya", "peach",
      "peru", "pink", "plum", "powder", "puff", "purple", "red", "rose", "rosy", "royal", "saddle", "salmon", "sandy", "seashell",
      "sienna", "sky", "slate", "smoke", "snow", "spring", "steel", "tan", "thistle", "tomato", "turquoise", "violet", "wheat",
      "white", "yellow",
    ];

    static readonly string[] TypeSize = ["STANDARD", "SMALL", "MEDIUM", "LARGE", "ECONOMY", "PROMO"];

    static readonly string[] TypeFinish = ["ANODIZED", "BURNISHED", "PLATED", "POLISHED", "BRUSHED"];

    static readonly string[] TypeMaterial = ["TIN", "NICKEL", "BRASS", "STEEL", "COPPER"];

    static readonly string[] ContainerSize = ["SM", "LG", "MED", "JUMBO", "WRAP"];

    static readonly string[] ContainerKind = ["CASE", "BOX", "BAG", "JAR", "PKG", "PACK", "CAN", "DRUM"];

    static readonly string[] Segments = ["AUTOMOBILE", "BUILDING", "FURNITURE", "MACHINERY", "HOUSEHOLD"];

    static readonly string[] Priorities = ["1-URGENT", "2-HIGH", "3-MEDIUM", "4-NOT SPECIFIED", "5-LOW"];

    static readonly string[] Instructions = ["DELIVER IN PERSON", "COLLECT COD", "NONE", "TAKE BACK RETURN"];

    static readonly string[] Modes = ["REG AIR", "AIR", "RAIL", "SHIP", "TRUCK", "MAIL", "FOB"];

    static readonly string[] Words =
    [
      "furiously", "sly", "careful", "blithe", "quick", "fluffy", "slow", "quiet", "ruthless", "thin", "close", "dogged", "daring",
      "brave", "stealthy", "permanent", "enticing", "idle", "busy", "regular", "final", "ironic", "even", "bold", "silent", "special",
      "pending", "unusual", "express", "foxes", "ideas", "theodolites", "pinto", "beans", "instructions", "dependencies", "excuses",
      "platelets", "asymptotes", "courts", "dolphins", "multipliers", "sauternes", "warthogs", "frets", "dinos", "attainments",
      "somas", "Tiresias", "patterns", "forges", "braids", "hockey", "players", "frays", "warhorses", "dugouts", "notornis",
      "epitaphs", "pearls", "tithes", "waters", "orbits", "gifts", "sheaves", "depths", "sentiments", "decoys", "realms", "pains",
      "grouches", "escapades", "requests", "deposits", "packages", "accounts", "sleep", "wake", "are", "cajole", "haggle", "nag",
      "use", "boost", "affix", "detect", "integrate", "maintain", "nod", "was", "lose", "sublate", "solve", "thrash", "promise",
      "engage", "hinder", "print", "x-ray", "breach", "eat", "grow", "impress", "mold", "poach", "serve", "run", "dazzle", "snooze",
      "doze", "unwind", "kindle", "play", "hang", "believe", "doubt", "about", "above", "according", "to", "across", "after",
      "against", "along", "alongside", "of", "among", "around", "at", "atop", "before", "behind", "beneath", "beside", "besides",
      "between", "beyond", "by", "despite", "during", "except", "for", "from", "in", "place", "inside", "instead", "into", "near",
      "on", "outside", "over", "past", "since", "through", "throughout", "toward", "under", "until", "up", "upon", "without",
      "with", "within", "quickly", "carefully", "slyly", "blithely", "furiously", "fluffily", "ironically", "finally",
    ];

    const int StartDay = 0;

    /// <summary>1992-01-01 to 1998-12-31.</summary>
    const int Days = 2557;

    static readonly DateOnly Start = new(1992, 1, 1);

    /// <summary>The specification's CURRENTDATE: 1995-06-17.</summary>
    static readonly int Current = new DateOnly(1995, 6, 17).DayNumber - Start.DayNumber;

    static readonly string[] Dates = Enumerable.Range(0, Days + 160).Select(d => Start.AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();

    readonly string pool = BuildPool();

    public long Suppliers => Math.Max(1, (long)(10_000 * scale));

    public long Parts => Math.Max(1, (long)(200_000 * scale));

    public long Customers => Math.Max(1, (long)(150_000 * scale));

    public long OrderCount => Math.Max(1, (long)(1_500_000 * scale));

    static string BuildPool()
    {
      var r = new Random(19);
      var sb = new StringBuilder(4 << 20);
      while (sb.Length < 4 << 20)
        sb.Append(Words[r.Next(Words.Length)]).Append(r.Next(8) == 0 ? ". " : " ");
      return sb.ToString();
    }

    string Text(Random r, int min, int max)
    {
      var length = r.Next(min, max + 1);
      return pool.Substring(r.Next(pool.Length - length), length);
    }

    static string Address(Random r)
    {
      const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789,. ";
      var length = r.Next(10, 41);
      return string.Create(length, r, (span, rr) =>
      {
        for (var i = 0; i < span.Length; ++i)
          span[i] = chars[rr.Next(chars.Length)];
      });
    }

    static string Phone(Random r, long nation) =>
        $"{nation + 10}-{r.Next(100, 1000)}-{r.Next(100, 1000)}-{r.Next(1000, 10000)}";

    static double Money(Random r, int minCents, int maxCents) => r.Next(minCents, maxCents + 1) / 100.0;

    public static double RetailPrice(long partkey) => (90000 + partkey / 10 % 20001 + 100 * (partkey % 1000)) / 100.0;

    /// <summary>The i-th of a part's four suppliers, by the specification's formula.</summary>
    public long PartSupplier(long partkey, int i)
    {
      var s = Suppliers;
      return (partkey + i * (s / 4 + (partkey - 1) / s)) % s + 1;
    }

    public IEnumerable<object[]> Region()
    {
      var r = new Random(1);
      for (var i = 0; i < Regions.Length; ++i)
        yield return [(long)i, Regions[i], Text(r, 31, 115)];
    }

    public IEnumerable<object[]> Nation()
    {
      var r = new Random(2);
      for (var i = 0; i < Nations.Length; ++i)
        yield return [(long)i, Nations[i].Name, (long)Nations[i].Region, Text(r, 31, 114)];
    }

    public IEnumerable<object[]> Supplier()
    {
      var r = new Random(3);
      var marked = new Random(4);
      var complaints = new HashSet<long>();
      var recommends = new HashSet<long>();
      var count = Math.Max(1, (long)(5 * scale));
      while (complaints.Count < Math.Min(count, Suppliers))
        complaints.Add(1 + marked.NextInt64(Suppliers));
      while (recommends.Count < Math.Min(count, Suppliers))
        recommends.Add(1 + marked.NextInt64(Suppliers));
      for (long k = 1; k <= Suppliers; ++k)
      {
        var nation = r.Next(25);
        var comment = Text(r, 25, 100);
        if (complaints.Contains(k))
          comment = "Customer " + comment[..Math.Min(20, comment.Length)] + " Complaints";
        else if (recommends.Contains(k))
          comment = "Customer " + comment[..Math.Min(20, comment.Length)] + " Recommends";
        yield return [k, $"Supplier#{k:D9}", Address(r), (long)nation, Phone(r, nation), Money(r, -99999, 999999), comment];
      }
    }

    public IEnumerable<object[]> Part()
    {
      var r = new Random(5);
      var picked = new int[5];
      for (long k = 1; k <= Parts; ++k)
      {
        for (var i = 0; i < 5; ++i)
        {
          int c;
          do
            c = r.Next(Colors.Length);
          while (Array.IndexOf(picked, c, 0, i) >= 0);
          picked[i] = c;
        }
        var name = string.Join(' ', picked.Select(c => Colors[c]));
        var m = r.Next(1, 6);
        yield return
        [
          k, name, $"Manufacturer#{m}", $"Brand#{m}{r.Next(1, 6)}",
          $"{TypeSize[r.Next(TypeSize.Length)]} {TypeFinish[r.Next(TypeFinish.Length)]} {TypeMaterial[r.Next(TypeMaterial.Length)]}",
          (long)r.Next(1, 51), $"{ContainerSize[r.Next(ContainerSize.Length)]} {ContainerKind[r.Next(ContainerKind.Length)]}",
          RetailPrice(k), Text(r, 5, 22),
        ];
      }
    }

    public IEnumerable<object[]> PartSupp()
    {
      var r = new Random(6);
      for (long k = 1; k <= Parts; ++k)
      {
        // Primary key order: a part's suppliers ascending.
        var suppliers = Enumerable.Range(0, 4).Select(i => PartSupplier(k, i)).Distinct().Order().ToArray();
        foreach (var s in suppliers)
          yield return [k, s, (long)r.Next(1, 10_000), Money(r, 100, 100_000), Text(r, 49, 198)];
      }
    }

    public IEnumerable<object[]> Customer()
    {
      var r = new Random(7);
      for (long k = 1; k <= Customers; ++k)
      {
        var nation = r.Next(25);
        yield return [k, $"Customer#{k:D9}", Address(r), (long)nation, Phone(r, nation), Money(r, -99999, 999999), Segments[r.Next(Segments.Length)], Text(r, 29, 116)];
      }
    }

    /// <summary>Each order, then its line items.</summary>
    public void Orders(Action<object[]> order, Action<object[]> line)
    {
      var r = new Random(8);
      var clerks = Math.Max(1, (int)(1000 * scale));
      var lines = new List<object[]>(7);
      for (long k = 1; k <= OrderCount; ++k)
      {
        long customer;
        do
          customer = 1 + r.NextInt64(Customers);
        while (customer % 3 == 0 && Customers > 2);
        var orderDay = StartDay + r.Next(Days - 151);
        var count = r.Next(1, 8);
        double total = 0;
        int finished = 0;
        lines.Clear();
        for (var n = 1; n <= count; ++n)
        {
          var part = 1 + r.NextInt64(Parts);
          var supplier = PartSupplier(part, r.Next(4));
          var quantity = r.Next(1, 51);
          var price = Math.Round(quantity * RetailPrice(part), 2);
          var discount = r.Next(0, 11) / 100.0;
          var tax = r.Next(0, 9) / 100.0;
          var ship = orderDay + r.Next(1, 122);
          var commit = orderDay + r.Next(30, 91);
          var receipt = ship + r.Next(1, 31);
          var returnFlag = receipt <= Current ? (r.Next(2) == 0 ? "R" : "A") : "N";
          var status = ship > Current ? "O" : "F";
          if (status == "F")
            ++finished;
          total += price * (1 + tax) * (1 - discount);
          lines.Add(
          [
            k, part, supplier, (long)n, (long)quantity, price, discount, tax, returnFlag, status, Dates[ship], Dates[commit], Dates[receipt],
            Instructions[r.Next(Instructions.Length)], Modes[r.Next(Modes.Length)], Text(r, 10, 43),
          ]);
        }
        var orderStatus = finished == count ? "F" : finished == 0 ? "O" : "P";
        order([k, customer, orderStatus, Math.Round(total, 2), Dates[orderDay], Priorities[r.Next(Priorities.Length)],
            $"Clerk#{1 + r.Next(clerks):D9}", 0L, Text(r, 19, 78)]);
        foreach (var l in lines)
          line(l);
      }
    }
  }

  interface IEngine : IDisposable
  {
    void Exec(string sql);

    /// <summary>A prepared insert into a table, taking a row.</summary>
    Action<object[]> Inserter(string table, int columns);

    /// <summary>Releases the inserters.</summary>
    void EndLoad();

    void Stabilize();

    double Run(string sql, out long rows);
  }

  sealed class ZoneTreeSql(string directory) : IEngine
  {
    readonly ZoneTreeSqlDatabase db = ZoneTreeSqlDatabase.Open(BenchStorage.Apply(new ZoneTreeSqlOptions
    {
      DataDirectory = directory,
      MaxDegreeOfParallelism = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_DOP"), out var dop) ? dop : Math.Min(Environment.ProcessorCount, 16),
      // ZTSQL_DISK_SEGMENT_MAX: ZoneTree's disk segment limit (default 20M records, at least
      // 10,000). A small limit gives SF 1 the bottom segments SF 10 has: a quick proxy for scale.
      DiskSegmentMaxItemCount = DiskSegmentMax,
    }));

    static readonly int DiskSegmentMax = int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_DISK_SEGMENT_MAX"), out var max) ? max : ZoneTree.Options.DefaultValues.DiskSegmentMaxItemCount;

    ZoneTreeSqlSession session;

    ZoneTreeSqlSession Session => session ??= db.OpenSession();

    public void Exec(string sql) => Session.Execute(sql);

    public Action<object[]> Inserter(string table, int columns)
    {
      var s = Session.Prepare($"INSERT INTO {table} VALUES ({string.Join(", ", Enumerable.Range(1, columns).Select(i => "?" + i))})");
      return row =>
      {
        for (var i = 0; i < row.Length; ++i)
        {
          switch (row[i])
          {
            case long l:
              s.Bind(i + 1, l);
              break;
            case double d:
              s.Bind(i + 1, d);
              break;
            default:
              s.Bind(i + 1, (string)row[i]);
              break;
          }
        }
        s.Execute();
      };
    }

    public void EndLoad()
    {
    }

    public void Stabilize()
    {
      db.Checkpoint();
      Exec("ANALYZE");
      if (DiskSegmentMax > 0 || Environment.GetEnvironmentVariable("ZTSQL_SEGMENTS") == "1")
      {
        var maintenance = db.Store.Tree.Maintenance.ZoneTree.Maintenance;
        Console.WriteLine($"disk segment {maintenance.DiskSegment.Length:N0} records, bottom segments: " +
            string.Join(", ", maintenance.BottomSegments.Select(x => x.Length.ToString("N0"))));
      }
    }

    public double Run(string sql, out long rows) => Run(sql, out rows, false);

    public double Run(string sql, out long rows, bool print)
    {
      using var s = Session.Prepare(sql);
      double sum = 0;
      rows = 0;
      while (s.Step())
      {
        ++rows;
        if (print)
          Console.WriteLine("  " + string.Join(" | ", Enumerable.Range(0, s.ColumnCount).Select(c => s.GetValue(c).ToString())));
        for (var c = 0; c < s.ColumnCount; ++c)
        {
          var v = s.GetValue(c);
          sum += v.IsNull ? 0 : v.Type switch
          {
            SqlType.Text => v.Span.Length,
            SqlType.Real => v.Double,
            _ => v.Int64,
          };
        }
      }
      return sum;
    }

    public void Dispose()
    {
      session?.Dispose();
      db.Dispose();
    }
  }

  sealed class SqliteRaw : IEngine
  {
    readonly sqlite3 db;

    public SqliteRaw(string path)
    {
      raw.sqlite3_open_v2(path, out db, raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE | raw.SQLITE_OPEN_NOMUTEX, null);
      Exec("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA cache_size=-1048576; PRAGMA mmap_size=1073741824; PRAGMA temp_store=MEMORY;");
    }

    public void Exec(string sql)
    {
      if (raw.sqlite3_exec(db, sql) != raw.SQLITE_OK)
        throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
    }

    sqlite3_stmt Prepare(string sql)
    {
      if (raw.sqlite3_prepare_v2(db, sql, out var s) != raw.SQLITE_OK)
        throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
      return s;
    }

    readonly List<sqlite3_stmt> inserts = [];

    /// <summary>
    /// Finalizes the inserts here: a statement left to the garbage collector is finalized
    /// on its thread, racing the connection, which is opened without a mutex.
    /// </summary>
    public void EndLoad()
    {
      foreach (var s in inserts)
        raw.sqlite3_finalize(s);
      inserts.Clear();
    }

    public Action<object[]> Inserter(string table, int columns)
    {
      var s = Prepare($"INSERT INTO {table} VALUES ({string.Join(", ", Enumerable.Range(1, columns).Select(i => "?" + i))})");
      inserts.Add(s);
      return row =>
      {
        for (var i = 0; i < row.Length; ++i)
        {
          switch (row[i])
          {
            case long l:
              raw.sqlite3_bind_int64(s, i + 1, l);
              break;
            case double d:
              raw.sqlite3_bind_double(s, i + 1, d);
              break;
            default:
              raw.sqlite3_bind_text(s, i + 1, (string)row[i]);
              break;
          }
        }
        if (raw.sqlite3_step(s) != raw.SQLITE_DONE)
          throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
        raw.sqlite3_reset(s);
      };
    }

    public void Stabilize() => Exec("ANALYZE; PRAGMA wal_checkpoint(TRUNCATE)");

    public double Run(string sql, out long rows)
    {
      var s = Prepare(sql);
      double sum = 0;
      rows = 0;
      int rc;
      while ((rc = raw.sqlite3_step(s)) == raw.SQLITE_ROW)
      {
        ++rows;
        var n = raw.sqlite3_column_count(s);
        for (var c = 0; c < n; ++c)
        {
          sum += raw.sqlite3_column_type(s, c) switch
          {
            raw.SQLITE_TEXT => raw.sqlite3_column_bytes(s, c),
            raw.SQLITE_FLOAT => raw.sqlite3_column_double(s, c),
            raw.SQLITE_NULL => 0,
            _ => raw.sqlite3_column_int64(s, c),
          };
        }
      }
      raw.sqlite3_finalize(s);
      if (rc != raw.SQLITE_DONE)
        throw new InvalidOperationException(raw.sqlite3_errmsg(db).utf8_to_string());
      return sum;
    }

    public void Dispose() => raw.sqlite3_close_v2(db);
  }

  static void Load(IEngine engine, Generator g)
  {
    foreach (var sql in Schema)
      engine.Exec(sql);
    engine.Exec("BEGIN");
    var inserters = Tables.ToDictionary(t => t.Table, t => engine.Inserter(t.Table, t.Columns));
    foreach (var row in g.Region())
      inserters["region"](row);
    foreach (var row in g.Nation())
      inserters["nation"](row);
    foreach (var row in g.Supplier())
      inserters["supplier"](row);
    foreach (var row in g.Part())
      inserters["part"](row);
    foreach (var row in g.PartSupp())
      inserters["partsupp"](row);
    foreach (var row in g.Customer())
      inserters["customer"](row);
    g.Orders(inserters["orders"], inserters["lineitem"]);
    engine.Exec("COMMIT");
    engine.EndLoad();
    foreach (var sql in Indexes)
      engine.Exec(sql);
  }

  /// <summary>Loads ZoneTree.Sql once and prints the plan and time of each selected query.</summary>
  public static void Explain(string root, double scale, int[] only)
  {
    if (Directory.Exists(root))
      Directory.Delete(root, true);
    Directory.CreateDirectory(root);
    using var engine = new ZoneTreeSql(Path.Combine(root, "zt"));
    Load(engine, new Generator(scale));
    engine.Stabilize();
    var queries = Queries(scale);
    // ZTSQL_SQL: extra statements to time, separated by '|'; given as queries 101, 102, ...
    var extra = Environment.GetEnvironmentVariable("ZTSQL_SQL");
    if (!string.IsNullOrEmpty(extra))
    {
      queries = [.. queries, .. extra.Split('|')];
      only = [.. only, .. Enumerable.Range(queries.Length - extra.Split('|').Length + 1, extra.Split('|').Length)];
    }
    foreach (var q in only.Length > 0 ? only : Enumerable.Range(1, queries.Length))
    {
      Console.WriteLine($"Q{q}");
      engine.Run("EXPLAIN QUERY PLAN " + queries[q - 1], out _, print: true);
      engine.Run(queries[q - 1], out _);
      var sw = Stopwatch.StartNew();
      engine.Run(queries[q - 1], out var rows);
      Console.WriteLine($"  {sw.Elapsed.TotalMilliseconds:N1} ms, {rows} rows");
      if (int.TryParse(Environment.GetEnvironmentVariable("ZTSQL_LOOP_SECONDS"), out var loop) && loop > 0)
      {
        Console.WriteLine("looping");
        var until = DateTime.UtcNow.AddSeconds(loop);
        var runs = 0;
        var gcs = GC.CollectionCount(0);
        sw.Restart();
        while (DateTime.UtcNow < until)
        {
          engine.Run(queries[q - 1], out _);
          ++runs;
        }
        Console.WriteLine($"  loop: {runs} runs, {sw.Elapsed.TotalMilliseconds / runs:N2} ms each, {(GC.CollectionCount(0) - gcs) / (double)runs:N2} gen0 GCs each");
      }
    }
  }

  /// <summary>Loads both engines at a scale factor and runs the 22 queries, best of repeats.</summary>
  public static void Run(string root, double scale, string[] engines, int repeats, int[] only)
  {
    var queries = Queries(scale);
    var selected = only.Length > 0 ? only : Enumerable.Range(1, queries.Length).ToArray();
    var results = new Dictionary<string, Dictionary<int, (double Ms, double Checksum, long Rows, string Error)>>();
    foreach (var name in engines)
    {
      if (Directory.Exists(root))
        Directory.Delete(root, true);
      Directory.CreateDirectory(root);
      IEngine engine = name switch
      {
        "zonetree-sql-native" => new ZoneTreeSql(Path.Combine(root, "zt")),
        "sqlite-raw" => new SqliteRaw(Path.Combine(root, "sqlite.db")),
        _ => throw new ArgumentException(name),
      };
      using (engine)
      {
        var sw = Stopwatch.StartNew();
        Load(engine, new Generator(scale));
        engine.Stabilize();
        Console.WriteLine($"{name}: loaded SF {scale} in {sw.Elapsed.TotalSeconds:N1} s");
        var r = results[name] = [];
        foreach (var q in selected)
        {
          var sql = queries[q - 1];
          try
          {
            var best = double.MaxValue;
            double checksum = 0;
            long count = 0;
            for (var i = 0; i < repeats; ++i)
            {
              sw.Restart();
              checksum = engine.Run(sql, out count);
              var ms = sw.Elapsed.TotalMilliseconds;
              best = Math.Min(best, ms);
              if (BenchStorage.Report)
                Console.WriteLine($"TRIAL,{q},{i + 1},{ms:R},{checksum:R},{count}");
            }
            r[q] = (best, checksum, count, null);
            Console.WriteLine($"  Q{q}: {best:N1} ms, {count} rows");
          }
          catch (Exception e)
          {
            r[q] = (double.NaN, 0, 0, e.Message);
            Console.WriteLine($"  Q{q}: {e.GetType().Name}: {e.Message}");
          }
        }
      }
      GC.Collect();
    }
    Console.WriteLine($"SF {scale}, best of {repeats}");
    Console.Write($"{"query",-8}");
    foreach (var e in engines)
      Console.Write($"{e,22}");
    if (engines.Length == 2)
      Console.Write($"{"speedup",10}");
    Console.WriteLine();
    double total0 = 0, total1 = 0;
    foreach (var q in selected)
    {
      Console.Write($"{"Q" + q,-8}");
      foreach (var e in engines)
        Console.Write($"{results[e][q].Ms,19:N1} ms");
      if (engines.Length == 2)
      {
        var a = results[engines[0]][q].Ms;
        var b = results[engines[1]][q].Ms;
        total0 += a;
        total1 += b;
        Console.Write($"{b / a,9:N2}x");
      }
      Console.WriteLine();
    }
    if (engines.Length == 2)
      Console.WriteLine($"{"total",-8}{total0,19:N1} ms{total1,19:N1} ms{total1 / total0,9:N2}x");
    foreach (var q in selected)
    {
      var first = results[engines[0]][q];
      foreach (var e in engines.Skip(1))
      {
        var other = results[e][q];
        var tolerance = 1e-6 * Math.Max(1, Math.Abs(first.Checksum));
        if (first.Error != null || other.Error != null || first.Rows != other.Rows || Math.Abs(first.Checksum - other.Checksum) > tolerance)
          Console.WriteLine($"MISMATCH Q{q}: {engines[0]} {first.Rows} rows {first.Checksum:R} {first.Error}, {e} {other.Rows} rows {other.Checksum:R} {other.Error}");
      }
    }
  }
}
