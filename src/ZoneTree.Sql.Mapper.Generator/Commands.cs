  // Each closed input type keeps a parameter layout for every SQL text it binds. The
  // first text skips the hash. A batch or a concurrent call retains its own immutable
  // reference. No bound values are cached.
  abstract class Inputs<T>
  {
    static Inputs<T>? first;
    static readonly Layouts<Inputs<T>> layouts = new();
    readonly string sql;
    readonly int[] fields;
    readonly bool write;
    readonly bool named;

    protected Inputs(string sql, string[]? names, int width)
    {
      this.sql = sql;
      named = names != null;
      var statements = SqlParser.Parse(sql);
      write = statements.Count == 1 && statements[0] is
        InsertStatement { Returning: null } or UpdateStatement { Returning: null } or DeleteStatement { Returning: null };
      int count = 0;
      foreach (var statement in statements)
        foreach (var p in statement.Parameters)
          count = Math.Max(count, p.Index);
      if (count == 0) throw new ArgumentException("The SQL has no parameters.", nameof(sql));
      fields = new int[count];
      if (names == null)
      {
        if (width != count) throw new ArgumentException($"SQL takes {count} values, but the row supplies {width}.");
        for (int i = 0; i < count; ++i) fields[i] = i;
        return;
      }
      foreach (var statement in statements)
      {
        foreach (var p in statement.Parameters)
        {
          if (p.Name == null) throw new ArgumentException("Use named placeholders such as @Id with object parameters.");
          int i = 0;
          while (i < names.Length && !p.Name.AsSpan(1).Equals(names[i], StringComparison.OrdinalIgnoreCase)) ++i;
          if (i == names.Length) throw new ArgumentException($"No supported readable property for '{p.Name}'.");
          fields[p.Index - 1] = i;
        }
      }
    }

    internal static Inputs<T> For(string sql, bool many = false)
    {
      var layout = Volatile.Read(ref first);
      if (layout == null || !ReferenceEquals(layout.sql, sql))
      {
        layout = layouts.Get(sql, static text => CreateInputs<T>(text));
        // Set once: threads that alternate texts would contend on a field rewritten per call.
        Interlocked.CompareExchange(ref first, layout, null);
      }
      if (many && !layout.write)
        throw new ArgumentException("ExecuteMany requires one INSERT, UPDATE or DELETE without RETURNING.");
      return layout;
    }

    protected abstract SqlArg Get(in T row, int field);

    internal void Bind(Statement statement, in T row)
    {
      if (named && row is null) throw new ArgumentNullException(nameof(row));
      for (int i = 0; i < fields.Length; ++i)
        Set(statement, i + 1, Get(row, fields[i]));
    }

    internal SqlArg[] Values(in T row)
    {
      if (named && row is null) throw new ArgumentNullException(nameof(row));
      var args = new SqlArg[fields.Length];
      for (int i = 0; i < fields.Length; ++i) args[i] = Get(row, fields[i]);
      return args;
    }
  }

  static void Set(Statement statement, int index, in SqlArg arg)
  {
    if (arg.Source == null) statement.Bind(index, arg.Value);
    else if (arg.Source is string text) statement.Bind(index, text);
    else statement.Bind(index, arg.Source);
  }

  static Command BoundCommand<T>(Session session, string sql, T parameters)
  {
    var inputs = Inputs<T>.For(sql);
    var command = new Command(session, sql);
    try
    {
      inputs.Bind(command.Statement, parameters);
      return command;
    }
    catch
    {
      command.Close();
      throw;
    }
  }

  static TResult Wait<TResult>(ValueTask<TResult> pending)
    => pending.IsCompletedSuccessfully ? pending.Result : pending.AsTask().GetAwaiter().GetResult();

  internal static long ExecuteMany<T>(this Session session, string sql, IReadOnlyList<T> rows, int batchSize = 256)
  {
#if MAPPER_SERVER
    return Wait(ExecuteManyAsync(session, sql, rows, default, batchSize));
#else
    ArgumentNullException.ThrowIfNull(rows);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
    if (rows.Count == 0) return 0;
    var inputs = Inputs<T>.For(sql, many: true);
    var command = new Command(session, sql);
    try
    {
      long changes = 0;
      for (int i = 0; i < rows.Count; ++i)
      {
        inputs.Bind(command.Statement, rows[i]);
        changes += command.Statement.Execute();
      }
      return changes;
    }
    finally { command.Close(); }
#endif
  }

  [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
  internal static async ValueTask<long> ExecuteManyAsync<T>(this Session session, string sql,
      IReadOnlyList<T> rows, CancellationToken cancellationToken = default, int batchSize = 256)
  {
    ArgumentNullException.ThrowIfNull(rows);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
    cancellationToken.ThrowIfCancellationRequested();
    int count = rows.Count;
    if (count == 0) return 0;
    var inputs = Inputs<T>.For(sql, many: true);
    long changes = 0;
#if MAPPER_SERVER
    var batch = session.CreateBatch();
    // Bound client memory and reuse the statements and their binding slots across requests.
    var statements = new Statement[Math.Min(count, batchSize)];
    for (int i = 0; i < count;)
    {
      batch.Clear();
      int size = Math.Min(count - i, statements.Length);
      for (int j = 0; j < size; ++j)
      {
        cancellationToken.ThrowIfCancellationRequested();
        var statement = statements[j] ??= session.Prepare(sql);
        inputs.Bind(statement, rows[i++]);
        batch.Add(statement);
      }
      changes += await batch.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }
#else
    var command = new Command(session, sql);
    try
    {
      for (int i = 0; i < count; ++i)
      {
        cancellationToken.ThrowIfCancellationRequested();
        inputs.Bind(command.Statement, rows[i]);
        changes += await command.Statement.ExecuteAsync(cancellationToken).ConfigureAwait(false);
      }
    }
    finally { command.Close(); }
#endif
    return changes;
  }
