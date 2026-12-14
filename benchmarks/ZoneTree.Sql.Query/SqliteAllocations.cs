using System.Runtime.InteropServices;

namespace ZoneTree.Sql.Query;

// Only installed in the separate allocation process, before SQLite is initialized.
// Keep SQLite's allocator and count its malloc/realloc requests, including resizing.
static unsafe class SqliteAllocations
{
  [StructLayout(LayoutKind.Sequential)]
  struct Methods
  {
    public delegate* unmanaged<int, nint> Malloc;
    public nint Free;
    public delegate* unmanaged<nint, int, nint> Realloc;
    public nint Size, Roundup, Init, Shutdown, AppData;
  }

  [DllImport("e_sqlite3", EntryPoint = "sqlite3_config")]
  static extern int Configure(int option, ref Methods methods);

  static Methods original;
  public static long Bytes;

  public static void Install()
  {
    const int GetMalloc = 5, SetMalloc = 4;
    if (Configure(GetMalloc, ref original) != 0)
      throw new InvalidOperationException("Cannot read the SQLite allocator.");
    var counting = original;
    counting.Malloc = &Malloc;
    counting.Realloc = &Realloc;
    if (Configure(SetMalloc, ref counting) != 0)
      throw new InvalidOperationException("Cannot install SQLite allocation counters.");
  }

  [UnmanagedCallersOnly]
  static nint Malloc(int size)
  {
    Interlocked.Add(ref Bytes, size);
    return original.Malloc(size);
  }

  [UnmanagedCallersOnly]
  static nint Realloc(nint address, int size)
  {
    Interlocked.Add(ref Bytes, size);
    return original.Realloc(address, size);
  }
}
