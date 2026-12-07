using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Dvelop.Sdk.IdentityProvider.Client;
using FakeItEasy;
using Microsoft.Extensions.Time.Testing;
using NUnit.Framework;

namespace Dvelop.Sdk.IdentityProviderMiddleware.UnitTest
{
    [TestFixture]
    public class IdentityProviderClientRefreshTest
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private FakeTimeProvider _clock;
        private FakeHttpMessageHandler _handler;
        private IdentityProviderClient _unit;
        private ConcurrentQueue<string> _logs;
        private int _sendCount;

        [SetUp]
        public void Setup()
        {
            _clock = new FakeTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
            _handler = A.Fake<FakeHttpMessageHandler>(o => o.CallsBaseMethods());
            _logs = new ConcurrentQueue<string>();
            _sendCount = 0;
            _unit = new IdentityProviderClient(new IdentityProviderClientOptions
            {
                HttpClient = new HttpClient(_handler),
                SystemBaseUri = new Uri("http://localhost/"),
                TimeProvider = _clock,
                LogCallBack = (_, message) => _logs.Enqueue(message),
                TenantInformationCallback = () => new TenantInformation
                    { SystemBaseUri = "http://localhost/", TenantId = "0" }
            });
        }

        [TearDown]
        public void TearDown()
        {
            _handler.Dispose();
        }

        /// <summary>The first call answers immediately, every following call is answered by <paramref name="followUp"/>.</summary>
        private void SetupHandler(Func<int, HttpResponseMessage> followUp)
        {
            A.CallTo(() => _handler.Send(A<HttpRequestMessage>.Ignored)).ReturnsLazily(() =>
            {
                var call = Interlocked.Increment(ref _sendCount);
                return call == 1 ? IdentityProviderClientTest.CreateValidateResponse() : followUp(call);
            });
        }

        private static async Task WaitUntil(Func<bool> condition, string description)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for: " + description);
                await Task.Delay(10).ConfigureAwait(false);
            }
        }

        [Test]
        public async Task RequestsOutsideRefreshWindowShouldNotRefresh()
        {
            SetupHandler(_ => IdentityProviderClientTest.CreateValidateResponse());
            await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);

            _clock.Advance(TimeSpan.FromMinutes(30));
            var principal = await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);

            Assert.That(principal, Is.Not.Null);
            await Task.Delay(100).ConfigureAwait(false);
            Assert.That(_sendCount, Is.EqualTo(1));
        }

        [Test]
        public async Task ExpiredSessionShouldBeValidatedAgain()
        {
            SetupHandler(_ => IdentityProviderClientTest.CreateValidateResponse());
            await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);

            _clock.Advance(TimeSpan.FromMinutes(61));
            var principal = await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);

            Assert.That(principal, Is.Not.Null);
            Assert.That(_sendCount, Is.EqualTo(2));
        }

        [Test]
        public async Task ConcurrentRequestsInRefreshWindowShouldTriggerOnlyOneRefresh()
        {
            using var gate = new ManualResetEventSlim(false);
            SetupHandler(_ =>
            {
                gate.Wait(Timeout);
                return IdentityProviderClientTest.CreateValidateResponse();
            });
            await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);

            // Lifetime is 60 minutes, so the refresh window is the last 5 minutes.
            _clock.Advance(TimeSpan.FromMinutes(56));
            var first = await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);
            Assert.That(first, Is.Not.Null);
            await WaitUntil(() => _sendCount == 2, "refresh request to reach the IdP");

            // Refresh is still in flight: further requests must be served from the cache without blocking or refreshing.
            var concurrent = Task.WhenAll(Enumerable.Range(0, 10)
                .Select(_ => Task.Run(() => _unit.GetClaimsPrincipalAsync("a&1"))));
            Assert.That(await concurrent.WaitAsync(Timeout).ConfigureAwait(false), Has.All.Not.Null);
            Assert.That(_sendCount, Is.EqualTo(2));

            gate.Set();
            await WaitUntil(() => _logs.Contains("Session refreshed"), "refresh to finish");

            // 62 minutes after start is past the original expiry (60) but inside the refreshed one (56 + 60).
            _clock.Advance(TimeSpan.FromMinutes(6));
            var afterOriginalExpiry = await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);
            Assert.That(afterOriginalExpiry, Is.Not.Null);
            Assert.That(_sendCount, Is.EqualTo(2));
        }

        [Test]
        public async Task FailedRefreshShouldKeepServingCachedSessionAndAllowRetry()
        {
            SetupHandler(call => call == 2
                ? throw new HttpRequestException("IdP unreachable")
                : IdentityProviderClientTest.CreateValidateResponse());
            await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);

            _clock.Advance(TimeSpan.FromMinutes(56));
            var principal = await _unit.GetClaimsPrincipalAsync("a&1").ConfigureAwait(false);
            Assert.That(principal, Is.Not.Null);
            await WaitUntil(() => _logs.Any(m => m.StartsWith("Refreshing the session failed")), "refresh to fail");

            // The failed refresh must have released its lock, so a later request in the window retries.
            await WaitUntil(() =>
            {
                Assert.That(_unit.GetClaimsPrincipalAsync("a&1").Result, Is.Not.Null);
                return _sendCount == 3;
            }, "retry of the refresh");
            await WaitUntil(() => _logs.Contains("Session refreshed"), "retried refresh to finish");
        }
    }
}
