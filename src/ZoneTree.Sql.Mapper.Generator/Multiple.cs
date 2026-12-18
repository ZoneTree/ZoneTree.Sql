  // Validate the entire script before starting. Never run a trailing write or
  // silently drop an empty result. Keep the layout of every script, as for inputs.
  sealed class Script
  {
    static Script? first;
    static readonly Layouts<Script> layouts = new();
    readonly string sql;
    readonly int count;
    readonly int width;
#if !MAPPER_SERVER
    internal readonly int[][] Slots;
    internal readonly string[]? Texts;
#endif

    Script(string sql)
    {
      this.sql = sql;
      var statements = SqlParser.Parse(sql);
      count = statements.Count;
#if !MAPPER_SERVER
      Slots = new int[count][];
      bool sharedNumbering = false;
#endif
      for (int i = 0; i < count; ++i)
      {
        if (statements[i] is not SelectStatement query)
          throw new ArgumentException("QueryMultiple accepts only SELECT or VALUES queries.", nameof(sql));
#if !MAPPER_SERVER
        var slots = Slots[i] = new int[query.Parameters.Count];
        bool hasEarlierParameters = width != 0;
#endif
        for (int j = 0; j < query.Parameters.Count; ++j)
        {
          var p = query.Parameters[j];
          width = Math.Max(width, p.Index);
#if !MAPPER_SERVER
          slots[j] = p.Index;
          if (hasEarlierParameters && (p.Name != null || p.End - p.Start == 1)) sharedNumbering = true;
#endif
        }
      }
#if !MAPPER_SERVER
      // Changing a placeholder also changes its implicit column name. Lease
      // the original statements separately only if their numbering is stable.
      if (!sharedNumbering)
      {
        Texts = new string[count];
        for (int i = 0; i < count; ++i)
          Texts[i] = sql[statements[i].Start..statements[i].End];
      }
#endif
    }

    internal static Script For(string sql, int results, int arguments)
    {
      var layout = Volatile.Read(ref first);
      if (layout == null || !ReferenceEquals(layout.sql, sql))
      {
        layout = layouts.Get(sql, static text => new Script(text));
        Interlocked.CompareExchange(ref first, layout, null);
      }
      if (layout.count != results || layout.width != arguments)
        throw new ArgumentException($"The script has {layout.count} queries and {layout.width} parameter slots. Received {results} result types and {arguments} values.");
      return layout;
    }
  }

  readonly struct Multiple
  {
#if MAPPER_SERVER
    readonly Command command;
#else
    readonly Session session;
    readonly Script layout;
    readonly List<Statement>? statements;
    readonly SqlArg[] args;
#endif

    internal Multiple(Session session, string sql, int count, SqlArg[] args)
    {
#if MAPPER_SERVER
      Script.For(sql, count, args.Length);
      command = new Command(session, sql, args, script: true);
#else
      this.session = session;
      layout = Script.For(sql, count, args.Length);
      if (layout.Texts == null) statements = session.PrepareScript(sql);
      this.args = args;
#endif
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<List<T>> ReadAsync<T>(int index, CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
#if MAPPER_SERVER
      var statement = command.Statement;
      if (!await statement.NextResultAsync(token).ConfigureAwait(false))
        throw new InvalidOperationException($"Missing result {index + 1}.");
      var rows = new List<T>();
      Projection<T>? reader = null;
      while (await statement.ReadResultAsync(token).ConfigureAwait(false))
      {
        reader ??= Cache<T>.Instance.Bind(statement);
        rows.Add(reader.Read(statement));
      }
      return rows;
#else
      var reader = Cache<T>.Instance;
      var command = statements == null ? new Command(session, layout.Texts![index]) : new Command(statements[index]);
      try
      {
        foreach (int slot in layout.Slots[index]) Set(command.Statement, slot, args[slot - 1]);
      }
      catch
      {
        await command.CloseAsync().ConfigureAwait(false);
        throw;
      }
      return await reader.AllAsync(command, token).ConfigureAwait(false);
#endif
    }

    internal ValueTask CloseAsync()
    {
#if MAPPER_SERVER
      return command.CloseAsync();
#else
      if (statements != null)
        foreach (var statement in statements) statement.Dispose();
      return default;
#endif
    }
  }
