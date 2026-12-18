/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using Moq;
using System;
using Alpaca.Markets;
using NUnit.Framework;
using System.Threading;
using QuantConnect.Util;
using QuantConnect.Tests;
using QuantConnect.Packets;
using System.Net.WebSockets;
using QuantConnect.Interfaces;
using System.Collections.Generic;
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.Alpaca.Tests
{
    [TestFixture]
    public class AlpacaBrokerageAdditionalTests
    {
        /// <inheritdoc cref="AlpacaBrokerage"/>
        private TestAlpacaBrokerage _alpacaBrokerage;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var (apiKey, apiKeySecret, isPaperTrading, accessToken) = AlpacaBrokerageTestHelpers.GetConfigParameters();

            var algorithmMock = new Mock<IAlgorithm>();
            _alpacaBrokerage = new TestAlpacaBrokerage(apiKey, apiKeySecret, isPaperTrading, algorithmMock.Object, accessToken);
        }

        [Test]
        public void ParameterlessConstructorComposerUsage()
        {
            var brokerage = Composer.Instance.GetExportedValueByTypeName<IDataQueueHandler>("AlpacaBrokerage");
            Assert.IsNotNull(brokerage);
        }

        /// <summary>
        /// Reproduces issue #72: when Alpaca is only a data provider the job carries no
        /// "alpaca-paper-trading" setting, so <see cref="AlpacaBrokerage.SetJob"/> must detect
        /// the paper environment from the api key's "PK" prefix. Routing the paper key to the
        /// live endpoint would throw "request is not authorized" while initializing, since the
        /// symbol mapper eagerly queries the trading api.
        /// </summary>
        [Test]
        public void DetectsPaperEnvironmentFromKeyPrefixWhenOnlyDataProvider()
        {
            var (apiKey, apiKeySecret, _, _) = AlpacaBrokerageTestHelpers.GetConfigParameters();
            if (!apiKey.StartsWith("PK", StringComparison.Ordinal))
            {
                Assert.Ignore("This test requires paper api credentials, whose key starts with 'PK'.");
            }

            var job = new LiveNodePacket
            {
                BrokerageData = new()
                {
                    ["alpaca-api-key"] = apiKey,
                    ["alpaca-api-secret"] = apiKeySecret
                }
            };

            using var brokerage = new AlpacaBrokerage();
            Assert.DoesNotThrow(() => brokerage.SetJob(job));
            Assert.IsTrue(brokerage.IsConnected);

            brokerage.Disconnect();
        }

        [Test]
        public void ConnectAndAuthenticateWhenHandshakeAnsweredWith429ThrowsWithHttpStatus()
        {
            // Arrange
            var rateLimitValues = Mock.Of<IRateLimitValues>(x => x.Limit == 10 && x.Remaining == 0 && x.ResetTimeUtc == new DateTime(2026, 12, 17, 12, 55, 26));
            var rateLimitException = new RateLimitExceededException(rateLimitValues, new WebSocketException("The server returned status code '429' when status code '101' was expected."));
            var streamingClient = new Mock<IAlpacaStreamingClient>();
            streamingClient.Setup(x => x.ConnectAndAuthenticateAsync(It.IsAny<CancellationToken>()))
                .Callback(() => streamingClient.Raise(x => x.OnError += null, rateLimitException))
                .ReturnsAsync(AuthStatus.Unauthorized);

            // Act
            var exception = Assert.Throws<InvalidOperationException>(() => AlpacaBrokerage.ConnectAndAuthenticate(streamingClient.Object));

            // Assert
            Assert.That(exception.Message, Does.Contain("429").And.Not.Contain("Unauthorized"));
            Assert.That(exception.InnerException, Is.SameAs(rateLimitException));
        }

        [Test, Explicit("Uses up the 10 order stream connections per minute that Alpaca allows from one address, then waits for the next minute")]
        public void ConnectWhenHandshakeLimitIsReachedRetriesUntilConnected()
        {
            // Arrange
            var (apiKey, apiKeySecret, _, _) = AlpacaBrokerageTestHelpers.GetConfigParameters();
            var rateLimitException = default(RateLimitExceededException);
            for (var i = 0; i <= 10 && rateLimitException == null; i++)
            {
                using var streamingClient = Environments.Paper.GetAlpacaStreamingClient(new SecretKey(apiKey, apiKeySecret));
                var onError = new Action<Exception>(exception =>
                {
                    rateLimitException ??= exception as RateLimitExceededException;
                });
                streamingClient.OnError += onError;
                try
                {
                    streamingClient.ConnectAndAuthenticateAsync().SynchronouslyAwaitTask();
                    streamingClient.DisconnectAsync().SynchronouslyAwaitTask();
                }
                finally
                {
                    streamingClient.OnError -= onError;
                }
            }
            Assert.That(rateLimitException, Is.Not.Null, "Alpaca refused none of the 11 connection requests, so the limit was not reached");
            Assert.That(rateLimitException.RateLimitValues, Is.Not.Null);
            Assert.That(rateLimitException.RateLimitValues.Limit, Is.GreaterThan(0));
            Assert.That(rateLimitException.RateLimitValues.Remaining, Is.EqualTo(0));
            Assert.That(rateLimitException.RateLimitValues.ResetTimeUtc, Is.GreaterThan(DateTime.UtcNow));

            // Act
            _alpacaBrokerage.Connect();

            // Assert
            Assert.That(_alpacaBrokerage.IsConnected, Is.True);
            Assert.That(DateTime.UtcNow, Is.GreaterThan(rateLimitException.RateLimitValues.ResetTimeUtc), "Connect did not wait for the rate limit reset");

            _alpacaBrokerage.Disconnect();
        }

        private static IEnumerable<Symbol> QuoteSymbolParameters
        {
            get
            {
                TestGlobals.Initialize();
                yield return Symbols.AAPL;
                yield return Symbols.BTCUSD;
                yield return Symbol.CreateOption(Symbols.AAPL, Symbols.AAPL.ID.Market, OptionStyle.American, OptionRight.Call, 600, new DateTime(2027, 12, 17));
            }
        }

        [Test, TestCaseSource(nameof(QuoteSymbolParameters))]
        public void GetLatestQuote(Symbol symbol)
        {
            var quote = _alpacaBrokerage.GetLatestQuotePublic(symbol);

            Assert.IsNotNull(quote);
            Assert.Greater(quote.AskSize, 0);
            Assert.Greater(quote.AskPrice, 0);
            Assert.Greater(quote.BidSize, 0);
            Assert.Greater(quote.BidPrice, 0);
        }

        internal class TestAlpacaBrokerage : AlpacaBrokerage
        {
            public TestAlpacaBrokerage(string apiKey, string apiKeySecret, bool isPaperTrading, IAlgorithm algorithm, string accessToken)
                : base(apiKey, apiKeySecret, accessToken, isPaperTrading, algorithm)
            {
            }

            public TestAlpacaBrokerage(string apiKey, string apiKeySecret, bool isPaperTrading, IOrderProvider orderProvider, ISecurityProvider securityProvider, string accessToken)
                : base(apiKey, apiKeySecret, accessToken, isPaperTrading, orderProvider, securityProvider)
            {
            }

            public IQuote GetLatestQuotePublic(Symbol symbol)
            {
                return GetLatestQuote(symbol);
            }
        }
    }
}