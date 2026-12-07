using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Dvelop.Sdk.IdentityProvider.Client
{
    /// <summary>
    /// Provides mutual exclusion per key. Callers using different keys never block each other.
    /// Semaphores are reference counted and removed as soon as the last user released them.
    /// </summary>
    internal sealed class AsyncNamedLock
    {
        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);
            public int ReferenceCount;
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();

        /// <summary>
        /// Waits asynchronously until the lock for <paramref name="key"/> is available.
        /// </summary>
        public async Task<IDisposable> LockAsync(string key)
        {
            var entry = Acquire(key);
            try
            {
                await entry.Semaphore.WaitAsync().ConfigureAwait(false);
            }
            catch
            {
                Release(key, entry, semaphoreHeld: false);
                throw;
            }
            return new Releaser(this, key, entry);
        }

        /// <summary>
        /// Takes the lock for <paramref name="key"/> only if it is free right now.
        /// </summary>
        /// <returns>The lock handle, or <c>null</c> if somebody else holds the lock.</returns>
        public IDisposable TryLock(string key)
        {
            var entry = Acquire(key);
            if (entry.Semaphore.Wait(0))
            {
                return new Releaser(this, key, entry);
            }
            Release(key, entry, semaphoreHeld: false);
            return null;
        }

        private Entry Acquire(string key)
        {
            lock (_entries)
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }
                entry.ReferenceCount++;
                return entry;
            }
        }

        private void Release(string key, Entry entry, bool semaphoreHeld)
        {
            lock (_entries)
            {
                if (--entry.ReferenceCount == 0)
                {
                    _entries.Remove(key);
                }
            }
            if (semaphoreHeld)
            {
                entry.Semaphore.Release();
            }
        }

        private sealed class Releaser : IDisposable
        {
            private readonly AsyncNamedLock _owner;
            private readonly string _key;
            private readonly Entry _entry;
            private int _disposed;

            public Releaser(AsyncNamedLock owner, string key, Entry entry)
            {
                _owner = owner;
                _key = key;
                _entry = entry;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _owner.Release(_key, _entry, semaphoreHeld: true);
                }
            }
        }
    }
}
