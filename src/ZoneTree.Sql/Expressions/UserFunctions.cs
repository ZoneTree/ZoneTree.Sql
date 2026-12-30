using ZoneTree.Sql.Catalog;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql
{
  /// <summary>A scalar function for SQL to call: the argument values in, the result out.</summary>
  public delegate SqlValue ZoneTreeSqlFunction(ReadOnlySpan<SqlValue> arguments);

  /// <summary>
  /// A collation's key for UTF-8 text: comparing keys byte by byte orders text as the
  /// collation does, and equal keys mean equal text.
  /// </summary>
  public delegate byte[] ZoneTreeSqlCollation(ReadOnlySpan<byte> utf8);

  /// <summary>Adds one row's argument values to an aggregate's state; returns the new state.</summary>
  public delegate TState ZoneTreeSqlAggregateStep<TState>(TState state, ReadOnlySpan<SqlValue> arguments);

  /// <summary>
  /// Produces the rows of a table-valued function (<see cref="ZoneTreeSqlDatabase.CreateTableFunction"/>) for a
  /// query: the session that runs it, the argument values, and the rows to add to.
  /// </summary>
  public delegate void ZoneTreeSqlTableFunction(ZoneTreeSqlSession session, ReadOnlySpan<SqlValue> arguments, ZoneTreeSqlTableRows rows);
}

namespace ZoneTree.Sql.Expressions
{
  /// <summary>
  /// The functions an application registered on a database. They take precedence over
  /// built-in functions of the same name. Registering one changes the version, so
  /// statements bind again.
  /// </summary>
  internal sealed class FunctionRegistry
  {
    readonly object gate = new();

    Dictionary<string, (int Arguments, ScalarFunction Function, long Version)> scalars = new(StringComparer.OrdinalIgnoreCase);

    Dictionary<string, (int Arguments, Func<AggregateFunction> Function)> aggregates = new(StringComparer.OrdinalIgnoreCase);

    Dictionary<string, TableFunction> tables = new(StringComparer.OrdinalIgnoreCase);

    long version;

    public long Version => Volatile.Read(ref version);

    /// <summary>
    /// No scalar or aggregate function is registered, so calls bind to the built-in ones without a lookup here.
    /// Table-valued functions do not count: they are looked up only for a name that is not built in.
    /// </summary>
    public bool IsEmpty => scalars.Count == 0 && aggregates.Count == 0;

    public void AddScalar(string name, int arguments, SqlType returnType, ZoneTreeSqlFunction function, bool deterministic)
    {
      ArgumentNullException.ThrowIfNull(function);
      var scalar = new ScalarFunction
      {
        Name = name,
        ReturnType = returnType,
        ArgumentTypes = [],
        Deterministic = deterministic,
        PropagatesNull = false,
        Registered = true,
        Invoke = (args, _) => Result(name, function(args), returnType),
      };
      lock (gate)
      {
        scalars = new(scalars, StringComparer.OrdinalIgnoreCase) { [name] = (arguments, scalar, version + 1) };
        Interlocked.Increment(ref version);
      }
    }

    public void AddAggregate<TState>(string name, int arguments, SqlType returnType, Func<TState> seed, ZoneTreeSqlAggregateStep<TState> step,
        Func<TState, SqlValue> result, Func<TState, TState, TState> merge)
    {
      ArgumentNullException.ThrowIfNull(seed);
      ArgumentNullException.ThrowIfNull(step);
      ArgumentNullException.ThrowIfNull(result);
      AggregateFunction Make() => new()
      {
        Name = name,
        ReturnType = returnType,
        ArgumentTypes = [],
        Mergeable = merge != null,
        Registered = true,
        CreateState = _ => new UserAggregateState<TState>(name, returnType, seed, step, result, merge),
      };
      lock (gate)
      {
        aggregates = new(aggregates, StringComparer.OrdinalIgnoreCase) { [name] = (arguments, Make) };
        Interlocked.Increment(ref version);
      }
    }

    public void AddTable(string name, int arguments, IReadOnlyList<(string Name, SqlType Type)> columns, ZoneTreeSqlTableFunction function)
    {
      ArgumentException.ThrowIfNullOrEmpty(name);
      ArgumentOutOfRangeException.ThrowIfLessThan(arguments, -1);
      ArgumentNullException.ThrowIfNull(columns);
      ArgumentNullException.ThrowIfNull(function);
      if (name.ToLowerInvariant() is "json_each" or "json_tree" or "generate_series" or "pragma_foreign_key_check")
        throw new ArgumentException($"{name} is a built-in table-valued function.", nameof(name));
      if (columns.Count == 0)
        throw new ArgumentException("A table-valued function has at least one column.", nameof(columns));
      var names = new string[columns.Count];
      var types = new SqlType[columns.Count];
      for (var i = 0; i < names.Length; ++i)
      {
        var (column, type) = columns[i];
        ArgumentException.ThrowIfNullOrEmpty(column, nameof(columns));
        if (type == SqlType.Null || !Enum.IsDefined(type))
          throw new ArgumentException($"The column {column} has no type.", nameof(columns));
        if (Array.FindIndex(names, 0, i, n => string.Equals(n, column, StringComparison.OrdinalIgnoreCase)) >= 0)
          throw new ArgumentException($"Two columns are named {column}.", nameof(columns));
        names[i] = column;
        types[i] = type;
      }
      var table = new TableFunction(name, arguments, names, types, function);
      lock (gate)
      {
        tables = new(tables, StringComparer.OrdinalIgnoreCase) { [name] = table };
        Interlocked.Increment(ref version);
      }
    }

    /// <summary>A registered table-valued function, or null; an error for the wrong number of arguments.</summary>
    public TableFunction Table(string name, int count)
    {
      if (!tables.TryGetValue(name, out var table))
        return null;
      if (table.Arguments >= 0 && table.Arguments != count)
        throw ZoneTreeSqlException.Error($"{table.Name}() takes {table.Arguments} argument{(table.Arguments == 1 ? "" : "s")}");
      return table;
    }

    /// <summary>A registered scalar function, or null; an error for the wrong number of arguments.</summary>
    public ScalarFunction Scalar(string name, int count)
    {
      if (!scalars.TryGetValue(name, out var entry))
        return null;
      if (entry.Arguments >= 0 && entry.Arguments != count)
        throw ZoneTreeSqlException.Error($"wrong number of arguments to function {name}()");
      return entry.Function;
    }

    public bool HasScalar(string name) => scalars.ContainsKey(name);

    public bool ScalarChangedSince(string name, long since) =>
        scalars.TryGetValue(name, out var entry) && entry.Version > since;

    public bool IsAggregate(string name, int count) =>
        aggregates.TryGetValue(name, out var entry) && (entry.Arguments < 0 || entry.Arguments == count);

    /// <summary>A registered aggregate, or null.</summary>
    public AggregateFunction Aggregate(string name, int count) =>
        IsAggregate(name, count) ? aggregates[name].Function() : null;

    /// <summary>A function's value as its declared type: NULL, the value, or its lossless conversion.</summary>
    internal static SqlValue Result(string name, SqlValue value, SqlType type)
    {
      if (value.IsNull)
        return SqlValue.NullOf(type);
      if (value.Type == type)
        return value;
      try
      {
        return Conversions.ConvertImplicit(in value, type);
      }
      catch (ZoneTreeSqlException)
      {
        throw ZoneTreeSqlException.Error($"{name}() returned a {value.Type.DeclaredName()} value for its {type.DeclaredName()} result");
      }
    }
  }

  /// <summary>A table-valued function the application registered: its columns, and what produces its rows.</summary>
  internal sealed record TableFunction(string Name, int Arguments, string[] Names, SqlType[] Types, ZoneTreeSqlTableFunction Function);

  /// <summary>An application's aggregate: one state per group, folded by its step.</summary>
  internal sealed class UserAggregateState<TState>(string name, SqlType type, Func<TState> seed, ZoneTreeSqlAggregateStep<TState> step,
      Func<TState, SqlValue> result, Func<TState, TState, TState> merge) : AggregateState
  {
    TState[] states = [];

    bool[] started = [];

    SqlValue[] arguments;

    protected override void Grow(int capacity)
    {
      Array.Resize(ref states, capacity);
      Array.Resize(ref started, capacity);
      groupCount = capacity;
    }

    public override void Update(int[] groups, Vector[] vectors, int count)
    {
      var args = arguments ??= new SqlValue[vectors.Length];
      for (var r = 0; r < count; ++r)
      {
        for (var a = 0; a < vectors.Length; ++a)
          args[a] = vectors[a].Get(r);
        var g = groups[r];
        states[g] = step(started[g] ? states[g] : seed(), args);
        started[g] = true;
      }
    }

    public override SqlValue Result(int group) =>
        FunctionRegistry.Result(name, result(group < started.Length && started[group] ? states[group] : seed()), type);

    public override void Merge(AggregateState other, int[] sources, int[] targets, int count)
    {
      if (merge == null)
        throw new InvalidOperationException($"{name} has no merge");
      var o = (UserAggregateState<TState>)other;
      for (var i = 0; i < count; ++i)
      {
        var s = sources[i];
        if (s >= o.started.Length || !o.started[s])
          continue;
        var t = targets[i];
        states[t] = started[t] ? merge(states[t], o.states[s]) : o.states[s];
        started[t] = true;
      }
    }
  }
}
