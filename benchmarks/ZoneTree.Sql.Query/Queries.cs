namespace ZoneTree.Sql.Query;

// SQL and values are fixed here so both engines see the same inputs, in the same order.
// Literal SQL is rendered before timing. No input comes from the command line.
sealed record Query(string Id, string Sql, int Trials, params object[][] Bindings)
{
  public string Database => Id[0] switch { 'S' => "sakila", 'N' => "northwind", _ => "employees" };

  public object[][] Inputs { get; } = Bindings.Length == 0 ? [[]] : Bindings;
  public string[] Literals { get; } = Bindings.Length == 0 ? [Sql] : Bindings.Select(values =>
  {
    var text = Sql;
    for (var i = 0; i < values.Length; i++)
    {
      var literal = values[i] is string s ? "'" + s.Replace("'", "''") + "'" : values[i].ToString();
      text = text.Replace($"?{i + 1}", literal);
    }
    return text;
  }).ToArray();

  public bool Ordered => Sql.Contains("ORDER BY");
  public bool Representative => Id is "S3" or "N4" or "E1";

  static object[][] Keys(params object[] keys) => keys.Select(k => new[] { k }).ToArray();

  static readonly object[][] Films = Keys(2, 516, 149, 800, 78, 397, 630, 951, 27, 419, 275, 757, 942, 180, 321, 602);
  static readonly object[][] Ranges = Films.Select(k => new object[] { k[0], (int)k[0] + 49 }).ToArray();
  static readonly object[][] Orders = Keys(10248, 15000, 21777, 10252, 25432, 26100, 12000, 19345, 20100, 23999, 16784, 26529);
  static readonly object[][] Employees = Keys(10001, 420004, 299999, 12345, 89123, 200100, 220000, 455000,
    475001, 10123, 499999, 250000, 400341, 45001, 100000, 499890);

  public static readonly Query[] All =
  [
    new("S1", "SELECT title FROM film WHERE film_id = ?1", 30000, Films),
    new("S1w", "SELECT * FROM film WHERE film_id = ?1", 20000, Films),
    new("S2", "SELECT title FROM film WHERE film_id = ?1", 30000, Keys(0, 1001, 2000, 10001, 1005, 1200, 3002, 9028)),
    new("S3", "SELECT film_id FROM film WHERE film_id BETWEEN ?1 AND ?2", 6000, Ranges),
    new("S3w", "SELECT * FROM film WHERE film_id BETWEEN ?1 AND ?2", 2000, Ranges),
    new("S4", "SELECT customer_id, first_name FROM customer WHERE last_name = ?1", 15000,
      Keys("SMITH", "LEWIS", "HERNANDEZ", "HANSEN", "FORMAN", "RICKETTS", "LYMAN", "MCADAMS")),
    new("S5", "SELECT rental_id, inventory_id, rental_date FROM rental WHERE customer_id = ?1", 3000,
      Keys(1, 23, 456, 567, 478, 222, 445, 29)),
    new("S6", "SELECT rental_id, rental_date FROM rental ORDER BY rental_date DESC, inventory_id DESC, customer_id DESC LIMIT 20", 2000),
    new("S7", """
      SELECT COUNT(*) FROM rental r
      JOIN inventory i ON r.inventory_id = i.inventory_id
      JOIN film f ON i.film_id = f.film_id
      WHERE f.film_id BETWEEN ?1 AND ?2
      """, 100, [100, 200], [680, 780], [435, 535], [1, 101]),
    new("S8", """
      SELECT c.customer_id, SUM(p.amount) FROM customer c
      JOIN payment p ON p.customer_id = c.customer_id GROUP BY c.customer_id
      """, 60),

    new("N1", "SELECT CompanyName, Country FROM Customers WHERE CustomerID = ?1", 30000,
      Keys("ALFKI", "ANATR", "ANTON", "AROUT", "BERGS", "BLAUS", "BLONP", "BOLID")),
    new("N2", """SELECT Quantity, UnitPrice FROM "Order Details" WHERE OrderID = ?1 AND ProductID = ?2""",
      20000, [10248, 11], [12000, 1], [20100, 4], [23999, 2], [10252, 20], [16784, 1], [10260, 41], [25432, 1]),
    new("N3", """SELECT ProductID, Quantity FROM "Order Details" WHERE OrderID = ?1""", 3000, Orders),
    new("N4", """
      SELECT o.OrderID, c.CompanyName, p.ProductName, d.Quantity, d.UnitPrice
      FROM Orders o JOIN Customers c ON c.CustomerID = o.CustomerID
      JOIN "Order Details" d ON d.OrderID = o.OrderID
      JOIN Products p ON p.ProductID = d.ProductID WHERE o.OrderID = ?1
      """, 1200, Orders),
    new("N5", """
      SELECT OrderID, CustomerID FROM Orders
      WHERE OrderDate >= '2016-01-01' AND OrderDate < '2017-01-01'
      """, 100),
    new("N6", """SELECT ProductID, SUM(Quantity) FROM "Order Details" GROUP BY ProductID""", 21),
    new("N7", """SELECT OrderID, SUM(UnitPrice * Quantity) FROM "Order Details" GROUP BY OrderID""", 21),
    new("N8", """
      SELECT c.CustomerID, SUM(CAST(d.UnitPrice AS REAL) * d.Quantity * (1 - d.Discount)) AS revenue
      FROM Customers c JOIN Orders o ON o.CustomerID = c.CustomerID
      JOIN "Order Details" d ON d.OrderID = o.OrderID
      GROUP BY c.CustomerID ORDER BY revenue DESC, c.CustomerID LIMIT 10
      """, 21),

    new("E1", "SELECT first_name, last_name FROM employees WHERE emp_id = ?1", 30000, Employees),
    new("E2", "SELECT from_date, to_date, salary FROM salaries WHERE emp_id = ?1", 6000, Employees),
    new("E3", "SELECT salary FROM salaries WHERE emp_id = ?1 ORDER BY from_date DESC LIMIT 1", 12000, Employees),
    new("E4", "SELECT AVG(salary) FROM salaries", 21),
    new("E5", "SELECT emp_id, salary FROM salaries WHERE to_date = '9999-01-01' AND salary > 100000", 21),
    new("E6", "SELECT emp_id, MAX(salary) FROM salaries GROUP BY emp_id", 21),
    new("E7", "SELECT emp_id, salary FROM salaries ORDER BY salary DESC, emp_id, from_date LIMIT 100", 21),
    new("E8", """
      SELECT d.dept_name, AVG(s.salary) FROM departments d
      JOIN dept_emp e ON e.dept_id = d.dept_id
      JOIN salaries s ON s.emp_id = e.emp_id
      WHERE e.to_date = '9999-01-01' AND s.to_date = '9999-01-01'
      GROUP BY d.dept_name
      """, 21),
  ];
}
