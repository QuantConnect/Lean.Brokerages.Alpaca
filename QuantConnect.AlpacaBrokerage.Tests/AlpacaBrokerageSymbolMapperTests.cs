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
using System.Threading;
using Alpaca.Markets;
using NUnit.Framework;
using QuantConnect.Tests;
using QuantConnect.Securities;
using QuantConnect.Securities.IndexOption;

namespace QuantConnect.Brokerages.Alpaca.Tests
{
    [TestFixture]
    public class AlpacaBrokerageSymbolMapperTests
    {
        /// <inheritdoc cref="AlpacaBrokerageSymbolMapper"/>
        private AlpacaBrokerageSymbolMapper _symbolMapper;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            var (apiKey, apiKeySecret, _, _) = AlpacaBrokerageTestHelpers.GetConfigParameters();

            var secretKey = new SecretKey(apiKey, apiKeySecret);
            var alpacaTradingClient = Environments.Paper.GetAlpacaTradingClient(secretKey);
            _symbolMapper = new(alpacaTradingClient);
        }

        [TestCase(AssetClass.UsOption, "AAPL240614C00100000", "AAPL", "2024/06/14", OptionRight.Call, 100)]
        [TestCase(AssetClass.UsOption, "AAPL240614P00100000", "AAPL", "2024/06/14", OptionRight.Put, 100)]
        [TestCase(AssetClass.UsOption, "AAPL240614C00235000", "AAPL", "2024/06/14", OptionRight.Call, 235)]
        [TestCase(AssetClass.UsOption, "QQQ240613C00484000", "QQQ", "2024/06/13", OptionRight.Call, 484)]
        [TestCase(AssetClass.UsOption, "QQQ240613C00484000", "QQQ", "2024/06/13", OptionRight.Call, 484)]
        [TestCase(AssetClass.UsOption, "SPX241220C05000000", "SPX", "2024/12/20", OptionRight.Call, 5000)]
        [TestCase(AssetClass.UsOption, "SPXW241220P05000000", "SPXW", "2024/12/20", OptionRight.Put, 5000)]
        public void ReturnsCorrectLeanSymbol(AssetClass brokerageAssetClass, string brokerageTicker, string expectedSymbol, DateTime expectedDateTime, OptionRight optionRight, decimal expectedStrike)
        {
            var leanSymbol = _symbolMapper.GetLeanSymbol(brokerageAssetClass, brokerageTicker);

            Assert.IsNotNull(leanSymbol);
            Assert.That(leanSymbol.ID.Date, Is.EqualTo(expectedDateTime));
            Assert.That(leanSymbol.ID.OptionRight, Is.EqualTo(optionRight));
            Assert.That(leanSymbol.ID.StrikePrice, Is.EqualTo(expectedStrike));
            Assert.That(leanSymbol.ID.Symbol, Is.EqualTo(expectedSymbol));
        }

        // Alpaca sends an index option under the same asset class as an equity option, only the root tells them apart.
        [TestCase("SPX241220C05000000", "SPX")]
        [TestCase("SPXW241220C05000000", "SPX")]
        [TestCase("VIXW241218P00020000", "VIX")]
        public void ReturnsIndexOptionOnItsIndex(string brokerageTicker, string expectedIndex)
        {
            var leanSymbol = _symbolMapper.GetLeanSymbol(AssetClass.UsOption, brokerageTicker);

            Assert.That(leanSymbol.SecurityType, Is.EqualTo(SecurityType.IndexOption));
            Assert.That(leanSymbol.ID.OptionStyle, Is.EqualTo(OptionStyle.European));
            Assert.That(leanSymbol.Underlying.SecurityType, Is.EqualTo(SecurityType.Index));
            Assert.That(leanSymbol.Underlying.Value, Is.EqualTo(expectedIndex));
        }

        [Test]
        public void CallGetLeanSymbolWithNullAssetClassShouldThrowException()
        {
            Assert.Throws<NotSupportedException>(() => _symbolMapper.GetLeanSymbol(null, "AAPL"));
        }

        [TestCase("AAPL", SecurityType.Equity, null, null, null, "AAPL")]
        [TestCase("INTL", SecurityType.Equity, null, null, null, "INTL")]
        [TestCase("AAPL", SecurityType.Option, OptionRight.Call, 100, "2024/06/14", "AAPL240614C00100000")]
        [TestCase("AAPL", SecurityType.Option, OptionRight.Call, 105, "2024/06/14", "AAPL240614C00105000")]
        [TestCase("AAPL", SecurityType.Option, OptionRight.Put, 265, "2024/06/14", "AAPL240614P00265000")]
        [TestCase("SPX", SecurityType.IndexOption, OptionRight.Call, 5000, "2024/12/20", "SPX241220C05000000")]
        [TestCase("SPXW", SecurityType.IndexOption, OptionRight.Put, 5000, "2024/12/20", "SPXW241220P05000000")]
        [TestCase("BTCUSDT", SecurityType.Crypto, null, null, null, "BTC/USDT")]
        [TestCase("ETHUSD", SecurityType.Crypto, null, null, null, "ETH/USD")]
        public void ReturnsCorrectBrokerageSymbol(string symbol, SecurityType securityType, OptionRight? optionRight, decimal? strike, DateTime? expiryDate, string expectedBrokerageSymbol)
        {
            var leanSymbol = GenerateLeanSymbol(symbol, securityType, optionRight, strike, expiryDate);
            var brokerageSymbol = _symbolMapper.GetBrokerageSymbol(leanSymbol);
            Assert.That(brokerageSymbol, Is.EqualTo(expectedBrokerageSymbol));
        }

        // Equity tickers change over the life of a SID. A Symbol carrying the historical permtick
        // (e.g. an order reloaded from disk) must still map to the ticker that is current today,
        // for the equity itself and for the option root alike.
        [TestCase("GOOCV", "GOOG", "GOOG260608C00005000", Description = "GOOCV was renamed to GOOG on 2014/04/02")]
        [TestCase("GOOG", "GOOGL", "GOOGL260608C00005000", Description = "GOOG was renamed to GOOGL on 2014/04/02")]
        public void ReturnsCurrentTickerAfterEquityTickerChange(string permtick, string currentTicker, string expectedOptionSymbol)
        {
            TestGlobals.Initialize();

            var current = Symbol.Create(currentTicker, SecurityType.Equity, Market.USA);
            var historical = new Symbol(current.ID, permtick);

            Assert.AreEqual(historical, current);
            Assert.AreNotEqual(historical.Value, current.Value);

            Assert.That(_symbolMapper.GetBrokerageSymbol(historical), Is.EqualTo(currentTicker));
            Assert.That(_symbolMapper.GetBrokerageSymbol(current), Is.EqualTo(currentTicker));

            var option = Symbol.CreateOption(historical, Market.USA, OptionStyle.American, OptionRight.Call, 5m, new DateTime(2026, 6, 8));
            Assert.That(_symbolMapper.GetBrokerageSymbol(option), Is.EqualTo(expectedOptionSymbol));
        }

        [TestCase("USDC/USD", "USDCUSD")]
        public void RegistersSymbolPropertiesForCryptoPairMissingFromDatabase(string brokerageSymbol, string leanTicker)
        {
            // USDC/USD is tradable on Alpaca but absent from the bundled crypto market database; the
            // symbol mapper registers it so it resolves as a tradable security.
            var leanSymbol = _symbolMapper.GetLeanSymbol(AssetClass.Crypto, brokerageSymbol);
            Assert.That(leanSymbol.Value, Is.EqualTo(leanTicker));
            Assert.That(_symbolMapper.GetBrokerageSymbol(leanSymbol), Is.EqualTo(brokerageSymbol));

            var symbolProperties = SymbolPropertiesDatabase.FromDataFolder()
                .GetSymbolProperties(Market.Coinbase, leanSymbol, SecurityType.Crypto, Currencies.USD);
            Assert.That(symbolProperties.MarketTicker, Is.EqualTo(brokerageSymbol));
        }

        [TestCase("BTCUSDTT")]
        [TestCase("ETH/USDT")]
        public void ThrowExceptionWrongLeanCryptoSymbol(string symbol)
        {
            var leanSymbol = GenerateLeanSymbol(symbol, SecurityType.Crypto);
            Assert.Throws<ArgumentException>(() => _symbolMapper.GetBrokerageSymbol(leanSymbol), $"The symbol '{symbol}' is not found in the brokerage symbol mappings for crypto.");
        }

        private Symbol GenerateLeanSymbol(string symbol, SecurityType securityType, OptionRight? optionRight = OptionRight.Call, decimal? strike = 0m, DateTime? expiryDate = default, OptionStyle? optionStyle = OptionStyle.American)
        {
            switch (securityType)
            {
                case SecurityType.Equity:
                    return Symbol.Create(symbol, SecurityType.Equity, Market.USA);
                case SecurityType.Option:
                    var underlying = Symbol.Create(symbol, SecurityType.Equity, Market.USA);
                    return Symbol.CreateOption(underlying, Market.USA, optionStyle.Value, optionRight.Value, strike.Value, expiryDate.Value);
                case SecurityType.IndexOption:
                    // the symbol is the option root (SPX, SPXW), the index comes from it
                    var index = Symbol.Create(IndexOptionSymbol.MapToUnderlying(symbol), SecurityType.Index, Market.USA);
                    return Symbol.CreateOption(index, symbol, Market.USA, OptionStyle.European, optionRight.Value, strike.Value, expiryDate.Value);
                case SecurityType.Crypto:
                    return Symbol.Create(symbol, securityType, Market.USA);
                default:
                    throw new NotSupportedException();
            }
        }
    }

    [TestFixture]
    public class AlpacaBrokerageSymbolMapperUnitTests
    {
        [TestCase("AIV1270115C00002500", "AIV", "AIV1", "2027/01/15", OptionRight.Call, 2.5)]
        [TestCase("SQQQ2270115P00018000", "SQQQ", "SQQQ2", "2027/01/15", OptionRight.Put, 18)]
        public void ParsesAdjustedOptionTicker(string brokerageTicker, string expectedUnderlying, string expectedRoot, DateTime expectedExpiry, OptionRight expectedRight, decimal expectedStrike)
        {
            var leanSymbol = AlpacaBrokerageSymbolMapper.ParseOptionTicker(brokerageTicker);

            var expected = Symbol.CreateOption(
                Symbol.Create(expectedUnderlying, SecurityType.Equity, Market.USA),
                expectedRoot,
                Market.USA,
                OptionStyle.American,
                expectedRight,
                expectedStrike,
                expectedExpiry);

            Assert.That(leanSymbol, Is.EqualTo(expected));
            Assert.That(leanSymbol.ID.Symbol, Is.EqualTo(expectedRoot));
            Assert.That(leanSymbol.Underlying.Value, Is.EqualTo(expectedUnderlying));
        }

        [Test]
        public void ParsesStandardAndIndexOptionTickers()
        {
            var equityOption = AlpacaBrokerageSymbolMapper.ParseOptionTicker("AAPL240614C00100000");
            Assert.That(equityOption.SecurityType, Is.EqualTo(SecurityType.Option));
            Assert.That(equityOption.ID.Symbol, Is.EqualTo("AAPL"));
            Assert.That(equityOption.Underlying.Value, Is.EqualTo("AAPL"));
            Assert.That(equityOption.ID.StrikePrice, Is.EqualTo(100m));
            Assert.That(equityOption.ID.Date, Is.EqualTo(new DateTime(2024, 6, 14)));
            Assert.That(equityOption.ID.OptionRight, Is.EqualTo(OptionRight.Call));

            var indexOption = AlpacaBrokerageSymbolMapper.ParseOptionTicker("SPXW241220P05000000");
            Assert.That(indexOption.SecurityType, Is.EqualTo(SecurityType.IndexOption));
            Assert.That(indexOption.ID.Symbol, Is.EqualTo("SPXW"));
            Assert.That(indexOption.Underlying.Value, Is.EqualTo("SPX"));
            Assert.That(indexOption.Underlying.SecurityType, Is.EqualTo(SecurityType.Index));
        }

        [TestCase("")]
        [TestCase("INVALID")]
        [TestCase("1234240614C00100000")]
        [TestCase("aapl240614C00100000")]
        public void RejectsInvalidOptionTickers(string brokerageTicker)
        {
            Assert.Throws<ArgumentException>(() => AlpacaBrokerageSymbolMapper.ParseOptionTicker(brokerageTicker));
        }

        [Test]
        public void GetLeanSymbolResolvesAdjustedOptionUnderlyingFromAlpacaAndCaches()
        {
            var tradingClient = new Mock<IAlpacaTradingClient>();
            tradingClient.Setup(c => c.ListAssetsAsync(It.IsAny<AssetsRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<IAsset>());

            var contract = new Mock<IOptionContract>();
            contract.Setup(c => c.UnderlyingSymbol).Returns("NEW");
            tradingClient.Setup(c => c.GetOptionContractBySymbolAsync("OLD1270115C00002500", It.IsAny<CancellationToken>()))
                .ReturnsAsync(contract.Object);

            var mapper = new AlpacaBrokerageSymbolMapper(tradingClient.Object);

            var first = mapper.GetLeanSymbol(AssetClass.UsOption, "OLD1270115C00002500");
            var second = mapper.GetLeanSymbol(AssetClass.UsOption, "OLD1270115C00002500");

            var expected = Symbol.CreateOption(
                Symbol.Create("NEW", SecurityType.Equity, Market.USA),
                "OLD1",
                Market.USA,
                OptionStyle.American,
                OptionRight.Call,
                2.5m,
                new DateTime(2027, 1, 15));

            Assert.That(first, Is.EqualTo(expected));
            Assert.That(second, Is.EqualTo(expected));
            tradingClient.Verify(c => c.GetOptionContractBySymbolAsync("OLD1270115C00002500", It.IsAny<CancellationToken>()), Times.Once);

            // Standard letter-only roots must not query Alpaca's option contract endpoint
            var standard = mapper.GetLeanSymbol(AssetClass.UsOption, "AAPL240614C00100000");
            Assert.That(standard.ID.Symbol, Is.EqualTo("AAPL"));
            tradingClient.Verify(c => c.GetOptionContractBySymbolAsync("AAPL240614C00100000", It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public void GetLeanSymbolFallsBackToStrippingDigitsWhenContractLookupFails()
        {
            var tradingClient = new Mock<IAlpacaTradingClient>();
            tradingClient.Setup(c => c.ListAssetsAsync(It.IsAny<AssetsRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<IAsset>());
            tradingClient.Setup(c => c.GetOptionContractBySymbolAsync("AIV1270115C00002500", It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Contract not found"));

            var mapper = new AlpacaBrokerageSymbolMapper(tradingClient.Object);

            var leanSymbol = mapper.GetLeanSymbol(AssetClass.UsOption, "AIV1270115C00002500");

            var expected = Symbol.CreateOption(
                Symbol.Create("AIV", SecurityType.Equity, Market.USA),
                "AIV1",
                Market.USA,
                OptionStyle.American,
                OptionRight.Call,
                2.5m,
                new DateTime(2027, 1, 15));

            Assert.That(leanSymbol, Is.EqualTo(expected));
        }

        [Test]
        public void GetLeanOptionSymbolCachesAdjustedRootAndIgnoresUnderlyingForLetterOnlyRoot()
        {
            var tradingClient = new Mock<IAlpacaTradingClient>();
            tradingClient.Setup(c => c.ListAssetsAsync(It.IsAny<AssetsRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<IAsset>());

            var mapper = new AlpacaBrokerageSymbolMapper(tradingClient.Object);

            // Adjusted root: uses and caches underlyingSymbol so GetLeanSymbol avoids API lookup
            var adjustedFromUniverse = mapper.GetLeanOptionSymbol("OLD1270115C00002500", "NEW");
            var adjustedFromMapper = mapper.GetLeanSymbol(AssetClass.UsOption, "OLD1270115C00002500");

            Assert.That(adjustedFromUniverse, Is.EqualTo(adjustedFromMapper));
            Assert.That(adjustedFromUniverse.ID.Symbol, Is.EqualTo("OLD1"));
            Assert.That(adjustedFromUniverse.Underlying.Value, Is.EqualTo("NEW"));
            tradingClient.Verify(c => c.GetOptionContractBySymbolAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

            // Letter-only root whose underlying differs (e.g. BRKB vs BRK.B): parses as before and matches GetLeanSymbol
            var letterOnlyFromUniverse = mapper.GetLeanOptionSymbol("BRKB240614C00400000", "BRK.B");
            var letterOnlyFromMapper = mapper.GetLeanSymbol(AssetClass.UsOption, "BRKB240614C00400000");

            Assert.That(letterOnlyFromUniverse, Is.EqualTo(letterOnlyFromMapper));
            Assert.That(letterOnlyFromUniverse.ID.Symbol, Is.EqualTo("BRKB"));
            Assert.That(letterOnlyFromUniverse.Underlying.Value, Is.EqualTo("BRKB"));
        }
    }
}