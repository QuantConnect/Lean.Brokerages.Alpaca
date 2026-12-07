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

using System;
using NUnit.Framework;
using System.Threading;
using QuantConnect.Data;
using QuantConnect.Tests;
using QuantConnect.Logging;
using QuantConnect.Data.Market;
using QuantConnect.Brokerages.Alpaca.Tests.Models;

namespace QuantConnect.Brokerages.Alpaca.Tests
{
    [TestFixture]
    public partial class AlpacaBrokerageTests
    {
        private static TestCaseData[] TestParameters
        {
            get
            {
                return new[]
                {
                    // valid parameters, for example
                    new TestCaseData(Symbols.ETHUSD, Resolution.Tick, false),
                    new TestCaseData(Symbols.AAPL, Resolution.Minute, false),
                    new TestCaseData(Symbols.AAPL, Resolution.Second, false),
                    new TestCaseData(Symbol.CreateOption(Symbols.AAPL, Symbols.AAPL.ID.Market, OptionStyle.American, OptionRight.Call, 230, new DateTime(2024, 12, 20)), Resolution.Second, false),
                    new TestCaseData(Symbol.CreateOption(Symbol.Create("SPX", SecurityType.Index, Market.USA), "SPX", Market.USA, OptionStyle.European, OptionRight.Call, 6500, new DateTime(2026, 12, 18)), Resolution.Second, false),
                    new TestCaseData(Symbol.CreateOption(Symbol.Create("SPX", SecurityType.Index, Market.USA), "SPXW", Market.USA, OptionStyle.European, OptionRight.Call, 7700, new DateTime(2026, 9, 25)), Resolution.Second, false),
                };
            }
        }

        [Test]
        public void SubscribingAnotherSymbolOfASubscribedContractKeepsItsQuotes()
        {
            var brokerage = (AlpacaBrokerage)Brokerage;
            var expiry = new DateTime(2027, 3, 19);
            var mapped = Symbol.CreateOption(Symbol.Create("GOOG", SecurityType.Equity, Market.USA), Market.USA, OptionStyle.American, OptionRight.Call, 290m, expiry);
            // an unmapped GOOG's option is sent as the same contract, GOOG270319C00290000
            var unmappedGOOG = new Symbol(SecurityIdentifier.GenerateEquity("GOOG", Market.USA, mapSymbol: false), "GOOG");
            var unmapped = Symbol.CreateOption(unmappedGOOG, Market.USA, OptionStyle.American, OptionRight.Call, 290m, expiry);
            var mappedConfig = new SubscriptionDataConfig(GetSubscriptionDataConfig<Tick>(mapped, Resolution.Tick), tickType: TickType.Quote);
            var unmappedConfig = new SubscriptionDataConfig(GetSubscriptionDataConfig<Tick>(unmapped, Resolution.Tick), tickType: TickType.Quote);

            var mappedData = brokerage.Subscribe(mappedConfig, (_, _) => { });
            try
            {
                brokerage.Subscribe(unmappedConfig, (_, _) => { });
                brokerage.Unsubscribe(unmappedConfig);
                AlpacaBrokerage.HandleQuoteReceived(new TestQuote("GOOG270319C00290000"));

                Assert.IsTrue(mappedData.MoveNext());
                Assert.IsNotNull(mappedData.Current, "the mapped subscription lost its quotes");
                Assert.AreEqual(mapped, mappedData.Current.Symbol);
            }
            finally
            {
                brokerage.Unsubscribe(mappedConfig);
            }
        }

        [Test]
        public void ResubscribingKeepsTheQuotesOfTheSymbolThatHeldTheContract()
        {
            var brokerage = (AlpacaBrokerage)Brokerage;
            var expiry = new DateTime(2027, 3, 19);
            var mapped = Symbol.CreateOption(Symbol.Create("GOOG", SecurityType.Equity, Market.USA), Market.USA, OptionStyle.American, OptionRight.Call, 290m, expiry);
            var unmappedGOOG = new Symbol(SecurityIdentifier.GenerateEquity("GOOG", Market.USA, mapSymbol: false), "GOOG");
            var unmapped = Symbol.CreateOption(unmappedGOOG, Market.USA, OptionStyle.American, OptionRight.Call, 290m, expiry);
            var mappedConfig = new SubscriptionDataConfig(GetSubscriptionDataConfig<Tick>(mapped, Resolution.Tick), tickType: TickType.Quote);
            var unmappedConfig = new SubscriptionDataConfig(GetSubscriptionDataConfig<Tick>(unmapped, Resolution.Tick), tickType: TickType.Quote);

            var mappedData = brokerage.Subscribe(mappedConfig, (_, _) => { });
            try
            {
                brokerage.Subscribe(unmappedConfig, (_, _) => { });
                // a reconnect resubscribes the subscription manager's symbols, in no set order
                brokerage.Resubscribe(new[] { unmapped, mapped });
                brokerage.Unsubscribe(unmappedConfig);
                AlpacaBrokerage.HandleQuoteReceived(new TestQuote("GOOG270319C00290000"));

                Assert.IsTrue(mappedData.MoveNext());
                Assert.IsNotNull(mappedData.Current, "the mapped subscription lost its quotes");
                Assert.AreEqual(mapped, mappedData.Current.Symbol);
            }
            finally
            {
                brokerage.Unsubscribe(mappedConfig);
            }
        }

        [Test, TestCaseSource(nameof(TestParameters))]
        public void StreamsData(Symbol symbol, Resolution resolution, bool throwsException)
        {
            var cancelationToken = new CancellationTokenSource();
            var brokerage = (AlpacaBrokerage)Brokerage;

            SubscriptionDataConfig[] configs;
            if (resolution == Resolution.Tick)
            {
                var tradeConfig = new SubscriptionDataConfig(GetSubscriptionDataConfig<Tick>(symbol, resolution), tickType: TickType.Trade);
                var quoteConfig = new SubscriptionDataConfig(GetSubscriptionDataConfig<Tick>(symbol, resolution), tickType: TickType.Quote);
                configs = new[] { tradeConfig, quoteConfig };
            }
            else
            {
                configs = new[] { GetSubscriptionDataConfig<QuoteBar>(symbol, resolution),
                    GetSubscriptionDataConfig<TradeBar>(symbol, resolution) };
            }

            foreach (var config in configs)
            {
                ProcessFeed(brokerage.Subscribe(config, (s, e) => { }),
                    cancelationToken,
                    (baseData) =>
                    {
                        if (baseData != null) { Log.Trace($"{baseData}"); }
                    });
            }

            Thread.Sleep(20000);

            foreach (var config in configs)
            {
                brokerage.Unsubscribe(config);
            }

            Thread.Sleep(20000);

            cancelationToken.Cancel();
        }
    }
}
