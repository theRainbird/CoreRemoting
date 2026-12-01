# CoreRemoting.Threading Namespace API Reference

This namespace contains async synchronization primitives and threading utilities for CoreRemoting, providing efficient async coordination mechanisms.

## Synchronization Primitives

### 🏗️ AsyncLock
**Namespace:** `CoreRemoting.Threading`

Awaitable mutual-exclusion lock. The lock object itself is awaited; the awaited value is an `IDisposable` handle that releases the lock when disposed (typically via `using`).

> **Note:** `AsyncLock` is built on `SemaphoreSlim(1, 1)`. It is **not reentrant** (a thread cannot acquire it twice) and it does **not** support cancellation tokens or timeouts. The previously documented `LockAsync(...)` / `TryLockAsync(...)` methods no longer exist.

#### Key Members

| Member | Return Type | Description |
|--------|-------------|-------------|
| `await asyncLock` | `IDisposable` | Acquires the lock; dispose the returned handle to release it |
| `Dispose()` | `void` | Releases the underlying semaphore |

#### Usage Examples

```csharp
private readonly AsyncLock _lock = new();

public async Task ProcessDataAsync()
{
    // Acquire by awaiting the lock itself; the using block releases it
    using (await _lock)
    {
        // Critical section - only one async flow can execute at a time
        await ProcessCriticalOperationAsync();
    }
}
```

---

### 🏗️ AsyncManualResetEvent
**Namespace:** `CoreRemoting.Threading`

Awaitable counterpart of `ManualResetEvent`. Supports multiple awaiters and manual set/reset control.

#### Constructors

| Constructor | Description |
|-------------|-------------|
| `AsyncManualResetEvent(bool set = false)` | Creates the event, optionally initially set |

#### Key Members

| Member | Type | Description |
|--------|------|-------------|
| `IsSet` | `bool` | Gets whether the event is currently set |
| `WaitAsync()` | `Task` | Waits for the event to be set |
| `Set()` | `void` | Sets the event, releasing all waiters |
| `Reset()` | `void` | Resets the event, causing future waiters to block |

> **Note:** `WaitAsync()` takes no parameters. There is no cancellation-token or timeout overload.

#### Usage Examples

```csharp
private readonly AsyncManualResetEvent _dataReady = new();

public async Task ProduceDataAsync()
{
    await GenerateDataAsync();
    _dataReady.Set(); // Signal consumers that data is ready
}

public async Task ConsumeDataAsync()
{
    await _dataReady.WaitAsync(); // Wait for data to be ready
    await ProcessDataAsync();
}
```

---

### 🏗️ AsyncCountdownEvent
**Namespace:** `CoreRemoting.Threading`

Awaitable counterpart of `CountdownEvent`. Signals when the count reaches zero.

#### Constructors

| Constructor | Description |
|-------------|-------------|
| `AsyncCountdownEvent(long initialCount = 0)` | Creates the event with an initial count |

#### Key Members

| Member | Type | Description |
|--------|------|-------------|
| `CurrentCount` | `long` | Gets the current count (prone to race conditions; use sparingly) |
| `WaitAsync()` | `Task` | Waits for the count to reach zero |
| `AddCount(long addCount = 1)` | `void` | Increases the count |
| `Signal(long signalCount = 1)` | `void` | Decreases the count |

> **Note:** There is no `Reset(int)` method. Use `AddCount` / `Signal` to adjust the count. `WaitAsync()` takes no parameters.

#### Usage Examples

```csharp
private readonly AsyncCountdownEvent _completion = new(3);

public async Task ProcessInParallelAsync()
{
    var tasks = new[]
    {
        ProcessItemAsync(1),
        ProcessItemAsync(2),
        ProcessItemAsync(3)
    };

    await Task.WhenAll(tasks);
    await _completion.WaitAsync(); // Returns once all three signalled
    Console.WriteLine("All parallel operations completed");
}

private async Task ProcessItemAsync(int item)
{
    try
    {
        await ProcessSingleItemAsync(item);
    }
    finally
    {
        _completion.Signal();
    }
}
```

---

### 🏗️ AsyncReaderWriterLock
**Namespace:** `CoreRemoting.Threading`

Simple async reader/writer lock. Allows multiple concurrent readers or an exclusive writer. Based on Michel Raynal's two-mutex + counter scheme.

> **Note:** The lock is entered either via the explicit `EnterReadLock`/`ExitReadLock` / `EnterWriteLock`/`ExitWriteLock` method pairs, or via the awaitable `Read` / `Write` properties that return an `IAsyncDisposable`. There are no `*Async`-suffixed methods, no `TryEnter` variants and no lock-upgrade support.

#### Key Members

| Member | Return Type | Description |
|--------|-------------|-------------|
| `EnterReadLock()` | `Task` | Enters the lock in read mode |
| `ExitReadLock()` | `Task` | Exits read mode (decrements the reader count) |
| `EnterWriteLock()` | `Task` | Enters the lock in write mode |
| `ExitWriteLock()` | `Task` | Exits write mode |
| `Read` | awaitable `IAsyncDisposable` | `using (await rwlock.Read)` — scoped read lock |
| `Write` | awaitable `IAsyncDisposable` | `using (await rwlock.Write)` — scoped write lock |
| `Dispose()` | `void` | Releases the underlying locks |

#### Usage Examples

```csharp
private readonly AsyncReaderWriterLock _cacheLock = new();
private readonly Dictionary<string, string> _cache = new();

public async Task<string> GetValueAsync(string key)
{
    using (await _cacheLock.Read) // Multiple readers allowed
    {
        return _cache.TryGetValue(key, out var value) ? value : null;
    }
}

public async Task SetValueAsync(string key, string value)
{
    using (await _cacheLock.Write) // Exclusive access
    {
        _cache[key] = value;
    }
}
```

---

### 🏗️ AsyncCounter
**Namespace:** `CoreRemoting.Threading`

Thread-safe counter that can be awaited until it reaches a given value.

#### Key Members

| Member | Return Type | Description |
|--------|-------------|-------------|
| `Value` | `int` | Gets the current counter value |
| `Increment()` | `AsyncCounter` | Increments the counter (returns `this` for fluent chaining) |
| `WaitForValue(int value)` | `Task<int>` | Awaits until the counter reaches the specified value |
| `this[int value]` | `Task<int>` | Indexer shorthand for `WaitForValue` |
| `operator ++` | `AsyncCounter` | `counter++` increments the counter |

> **Note:** `Increment()` returns the counter (not a `long`), and there is no `Decrement`, `Add` or `SetValue` method.

#### Usage Examples

```csharp
private readonly AsyncCounter _counter = new();

public async Task RunAsync()
{
    // Wait until the counter reaches 3
    await _counter.WaitForValue(3);

    // Or via the indexer
    await _counter[5];

    // Increment (also usable as counter++ )
    _counter.Increment();
}
```

---

### 🏗️ AtomicBool
**Namespace:** `CoreRemoting.Threading`

Thread-safe boolean flag using acquire/release semantics.

> **Note:** This is a mutable **struct**. Always use it as a field; never copy it into a local variable, because operations on a copy won't affect the original.

#### Key Members

| Member | Return Type | Description |
|--------|-------------|-------------|
| `Value` | `bool` | Gets whether the flag is set |
| `Set()` | `void` | Sets the flag to `true` |
| `Set(bool value)` | `void` | Sets the flag to the given value |
| `TrySet()` | `bool` | Sets to `true`; returns `true` if it was `false` before |
| `Reset()` | `void` | Sets the flag to `false` |
| `TryReset()` | `bool` | Sets to `false`; returns `true` if it was `true` before |

#### Usage Examples

```csharp
private AtomicBool _started;

public void StartOnce()
{
    // Only the first caller proceeds
    if (!_started.TrySet())
        return;

    DoStart();
}
```

---

## Thread Pool Interface

### 🔄 IThreadPool
**Namespace:** `CoreRemoting.Threading`

Simple thread-pool abstraction. Extends `IDisposable`.

#### Key Members

| Member | Return Type | Description |
|--------|-------------|-------------|
| `QueueUserWorkItem(WaitCallback work, object obj)` | `void` | Queues a callback with state for execution |

#### Implementations

| Class | Description |
|-------|-------------|
| `ClrThreadPool` | Thin wrapper over the built-in CLR `ThreadPool` (sealed) |
| `SimpleLockThreadPool` | Custom fixed-concurrency pool with a lock-based work queue (sealed) |

### 🏗️ ClrThreadPool
**Namespace:** `CoreRemoting.Threading`

Sealed `IThreadPool` implementation that delegates to `System.Threading.ThreadPool.QueueUserWorkItem`.

### 🏗️ SimpleLockThreadPool
**Namespace:** `CoreRemoting.Threading`

Sealed thread pool with a simple lock-based work queue (based on Joe Duffy's custom thread pool series). Runs a fixed number of worker threads.

#### Constructors

| Constructor | Description |
|-------------|-------------|
| `SimpleLockThreadPool()` | Processor-count concurrency, execution context flowed |
| `SimpleLockThreadPool(int concurrencyLevel)` | Fixed concurrency level |
| `SimpleLockThreadPool(int concurrencyLevel, int limit)` | Fixed concurrency with a queue high-watermark |
| `SimpleLockThreadPool(bool flowExecutionContext)` | Default concurrency, configurable context flowing |
| `SimpleLockThreadPool(int concurrencyLevel, bool flowExecutionContext, int limit = 0)` | Full control |

#### Key Members

| Member | Type | Description |
|--------|------|-------------|
| `WorkerThreadName` | `string` | Name assigned to worker threads (no effect once started) |
| `DisposalTimeoutMs` | `int` | Timeout waiting for worker threads to finish on dispose (default 5000) |
| `QueueUserWorkItem(WaitCallback work, object obj)` | `void` | Queues a work item |
| `Stop()` | `void` | Stops dispatching and clears the queue (does not wait for threads) |
| `Dispose()` | `void` | Stops and joins the worker threads |

---

## See Also

- [CoreRemoting](CoreRemoting.md) - Core client and server classes
- [CoreRemoting.Channels](CoreRemoting-Channels.md) - Transport layer
- [CoreRemoting.RpcMessaging](CoreRemoting-RpcMessaging.md) - Message framework
- [CoreRemoting.Toolbox](CoreRemoting-Toolbox.md) - Additional utilities
