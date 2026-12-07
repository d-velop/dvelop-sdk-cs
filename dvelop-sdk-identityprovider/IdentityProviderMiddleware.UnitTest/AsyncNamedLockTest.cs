using System;
using System.Threading.Tasks;
using Dvelop.Sdk.IdentityProvider.Client;
using NUnit.Framework;

namespace Dvelop.Sdk.IdentityProviderMiddleware.UnitTest
{
    [TestFixture]
    public class AsyncNamedLockTest
    {
        [Test]
        public async Task SameKeyShouldBlockUntilReleased()
        {
            var unit = new AsyncNamedLock();
            var first = await unit.LockAsync("a").ConfigureAwait(false);

            var second = unit.LockAsync("a");
            await Task.Delay(100).ConfigureAwait(false);
            Assert.That(second.IsCompleted, Is.False);

            first.Dispose();
            using (await second.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            {
                Assert.That(second.IsCompletedSuccessfully, Is.True);
            }
        }

        [Test]
        public async Task DifferentKeysShouldNotBlockEachOther()
        {
            var unit = new AsyncNamedLock();
            using (await unit.LockAsync("a").ConfigureAwait(false))
            {
                var other = unit.LockAsync("b");
                using (await other.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
                {
                    Assert.That(other.IsCompletedSuccessfully, Is.True);
                }
            }
        }

        [Test]
        public async Task TryLockShouldReturnNullWhileHeldAndSucceedAfterRelease()
        {
            var unit = new AsyncNamedLock();
            var held = await unit.LockAsync("a").ConfigureAwait(false);

            Assert.That(unit.TryLock("a"), Is.Null);
            Assert.That(unit.TryLock("b"), Is.Not.Null);

            held.Dispose();
            var again = unit.TryLock("a");
            Assert.That(again, Is.Not.Null);
            again.Dispose();
        }

        [Test]
        public async Task FailedTryLockShouldNotLeakReferenceCount()
        {
            var unit = new AsyncNamedLock();
            var held = await unit.LockAsync("a").ConfigureAwait(false);
            for (var i = 0; i < 10; i++)
            {
                Assert.That(unit.TryLock("a"), Is.Null);
            }
            held.Dispose();

            // would deadlock/fail if failed TryLock calls had left the entry pinned in a bad state
            using (await unit.LockAsync("a").WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false))
            {
                Assert.That(unit.TryLock("a"), Is.Null);
            }
        }

        [Test]
        public async Task DisposingTwiceShouldReleaseOnlyOnce()
        {
            var unit = new AsyncNamedLock();
            var first = await unit.LockAsync("a").ConfigureAwait(false);
            first.Dispose();
            var second = await unit.LockAsync("a").ConfigureAwait(false);

            first.Dispose();

            Assert.That(unit.TryLock("a"), Is.Null);
            second.Dispose();
        }
    }
}
