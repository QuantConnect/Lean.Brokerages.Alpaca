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

using NUnit.Framework;
using QuantConnect.Interfaces;
using QuantConnect.Logging;
using QuantConnect.Orders;
using QuantConnect.Orders.TimeInForces;
using QuantConnect.Securities;
using QuantConnect.Securities.Option;
using QuantConnect.Tests;
using QuantConnect.Tests.Brokerages;
using QuantConnect.Util;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AlpacaMarket = Alpaca.Markets;
using TradeEvent = Alpaca.Markets.TradeEvent;
using OrderSide = Alpaca.Markets.OrderSide;
using OrderType = Alpaca.Markets.OrderType;
using OrderClass = Alpaca.Markets.OrderClass;
using AssetClass = Alpaca.Markets.AssetClass;
using QuantConnect.Brokerages.Alpaca.Tests.Models;
using static QuantConnect.Brokerages.Alpaca.Tests.AlpacaBrokerageAdditionalTests;

namespace QuantConnect.Brokerages.Alpaca.Tests
{
    [TestFixture]
    public partial class AlpacaBrokerageTests : BrokerageTests
    {
        /// <summary>
        /// Keeps the tests under the pace Alpaca allows: it accepts 10 logins to the order stream per minute
        /// for one key and answers the next one with "unauthorized". Each test connects once.
        /// </summary>
        private static readonly RateGate _orderStreamLoginRateGate = new(9, Time.OneMinute);

        private TestAlpacaBrokerage AlpacaBrokerage => Brokerage as TestAlpacaBrokerage;

        protected override Symbol Symbol { get; } = Symbols.AAPL;
        protected override SecurityType SecurityType { get; }

        protected override BrokerageName BrokerageName => BrokerageName.Alpaca;

        protected override IBrokerage CreateBrokerage(IOrderProvider orderProvider, ISecurityProvider securityProvider)
        {
            var (apiKey, apiKeySecret, isPaperTrading, accessToken) = AlpacaBrokerageTestHelpers.GetConfigParameters();

            _orderStreamLoginRateGate.WaitToProceed();
            return new TestAlpacaBrokerage(apiKey, apiKeySecret, isPaperTrading, orderProvider, securityProvider, accessToken);
        }
        protected override bool IsAsync() => false;
        protected override decimal GetAskPrice(Symbol symbol)
        {
            return AlpacaBrokerage.GetLatestQuotePublic(symbol).AskPrice;
        }

        /// <summary>
        /// Gives stop and trailing stop orders twice the time, because they fill on a price move only and an order
        /// that crosses zero needs two of them. Moves a sell stop order to just under the bid instead of to the ask,
        /// because Alpaca refuses a sell stop at or above the current price: "stop price must be less than current price".
        /// Sets the limit of a stop limit order past its stop, so the order fills once the stop triggers. With the limit
        /// at the stop, the second part of an order that crosses zero rests when the price moves on, and nothing
        /// changes an order that is partially filled.
        /// </summary>
        protected override void ModifyOrderUntilFilled(Order order, OrderTestParameters parameters, double secondsTimeout = 90)
        {
            if (order.Type is not (Orders.OrderType.StopMarket or Orders.OrderType.StopLimit or Orders.OrderType.TrailingStop))
            {
                base.ModifyOrderUntilFilled(order, parameters, secondsTimeout);
                return;
            }

            var isSellStop = order.Direction == OrderDirection.Sell && order.Type != Orders.OrderType.TrailingStop;
            ModifyOrdersUntilFilled([order], () =>
            {
                var quote = AlpacaBrokerage.GetLatestQuotePublic(order.Symbol);
                var price = isSellStop ? quote.BidPrice - 0.01m : quote.AskPrice;
                if (order is not StopLimitOrder stopLimitOrder)
                {
                    return parameters.ModifyOrderToFill(Brokerage, order, price);
                }

                if (stopLimitOrder.StopPrice == price)
                {
                    return false;
                }

                var limitPrice = Math.Round(order.Direction == OrderDirection.Sell ? price * 0.99m : price * 1.01m, 2);
                order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id, new UpdateOrderFields { StopPrice = price, LimitPrice = limitPrice }));
                return true;
            }, 2 * secondsTimeout);
        }

        /// <summary>
        /// Cancels the orders a test left open and waits for Alpaca to confirm each cancel. The base teardown closes
        /// the holdings right after it asks to cancel, while Alpaca still reserves the quantity for the open order
        /// and refuses the closing order: "insufficient qty available for order".
        /// </summary>
        [TearDown]
        public void CancelOpenOrdersAndWait()
        {
            foreach (var order in OrderProvider.GetOpenOrders(order => order.BrokerId.Count > 0))
            {
                OrderCancelledResetEvent.Reset();
                if (Brokerage.CancelOrder(order))
                {
                    OrderCancelledResetEvent.WaitOne(TimeSpan.FromSeconds(20));
                }
            }
        }

        /// <summary>
        /// Provides the data required to test each order type in various cases
        /// </summary>
        private static IEnumerable<TestCaseData> EquityOrderParameters
        {
            get
            {
                var AAPL = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
                yield return new TestCaseData(new MarketOrderTestParameters(AAPL));
                yield return new TestCaseData(new LimitOrderTestParameters(AAPL, 370m, 300m));
                yield return new TestCaseData(new StopMarketOrderTestParameters(AAPL, 370m, 300m));
                yield return new TestCaseData(new StopLimitOrderTestParameters(AAPL, 370m, 300m));
                var CIFR = Symbol.Create("CIFR", SecurityType.Equity, Market.USA);
                yield return new TestCaseData(new TrailingStopOrderTestParameters(CIFR, 8m, 5.5m, 0.02m, trailingAsPercentage: true));
                var MARA = Symbol.Create("MARA", SecurityType.Equity, Market.USA);
                yield return new TestCaseData(new TrailingStopOrderTestParameters(MARA, 9m, 4.5m, 0.5m, trailingAsPercentage: false, trailingOffsetAmount: 0.01m));
            }
        }

        /// <summary>
        /// Provides the data required to test each order type in various cases
        /// </summary>
        private static IEnumerable<TestCaseData> OptionOrderParameters
        {
            get
            {

                var option = Symbol.CreateOption(Symbols.AAPL, Symbols.AAPL.ID.Market, OptionStyle.American, OptionRight.Call, 600, new DateTime(2027, 12, 17));
                yield return new TestCaseData(new MarketOrderTestParameters(option));
                yield return new TestCaseData(new LimitOrderTestParameters(option, 5m, 0.2m));

                var indexOption = Symbol.CreateOption(Symbol.Create("SPX", SecurityType.Index, Market.USA), "SPXW", Market.USA, OptionStyle.European, OptionRight.Call, 9500, new DateTime(2027, 3, 31));
                yield return new TestCaseData(new MarketOrderTestParameters(indexOption));
                yield return new TestCaseData(new LimitOrderTestParameters(indexOption, 5m, 0.2m));

                // see https://docs.alpaca.markets/docs/options-trading-overview
                yield return new TestCaseData(new StopMarketOrderTestParameters(option, 5m, 0.2m)).Explicit("Not supported by alpaca");
                yield return new TestCaseData(new StopLimitOrderTestParameters(option, 5m, 0.2m)).Explicit("Not supported by alpaca");
            }
        }

        /// <summary>
        /// Provides the data required to test each order type in various cases
        /// </summary>
        private static IEnumerable<TestCaseData> CryptoOrderParameters
        {
            get
            {
                var ETHUSD = Symbol.Create("ETHUSD", SecurityType.Crypto, Market.Coinbase);
                yield return new TestCaseData(new MarketOrderTestParameters(ETHUSD));
                yield return new TestCaseData(new LimitOrderTestParameters(ETHUSD, 2500m, 1200m));
                yield return new TestCaseData(new StopLimitOrderTestParameters(ETHUSD, 2500m, 1200m)).Explicit("The WebSocket does not return an update order event, which is necessary for this test case to pass.");
            }
        }

        /// <summary>
        /// Provides the data required to test the combo orders: a bull call spread whose first limit prices cannot fill,
        /// so the order rests until it is cancelled or its price is changed. A 10 point wide call spread is never worth
        /// more than 10, so nobody pays 20 for it (short side), and nobody sells it for 0.05 (long side).
        /// The price step is 30%: the Lean test helper rounds the new price to a multiple of 2, a smaller step gives
        /// the same price twice, and Alpaca refuses a change that changes nothing ("order parameters are not changed").
        /// </summary>
        private static IEnumerable<TestCaseData> ComboOrderParameters
        {
            get
            {
                var canonical = Symbol.CreateCanonicalOption(Symbols.AAPL);
                yield return new TestCaseData(new ComboLimitOrderTestParameters(
                    OptionStrategies.BullCallSpread(canonical, leg1Strike: 250m, leg2Strike: 260m, new DateTime(2026, 12, 18)),
                    askPrice: 20m,
                    bidPrice: 0.05m,
                    limitPriceAdjustmentFactor: 1.3m)).SetArgDisplayNames("AAPL bull call spread 250/260 2026-12-18");

                // Index option: the strikes must be listed contracts near the index level on the run day.
                var spx = Symbol.CreateCanonicalOption(Symbol.Create("SPX", SecurityType.Index, Market.USA));
                yield return new TestCaseData(new ComboLimitOrderTestParameters(
                    OptionStrategies.BullCallSpread(spx, leg1Strike: 6500m, leg2Strike: 6600m, new DateTime(2026, 12, 18)),
                    askPrice: 200m,
                    bidPrice: 0.05m,
                    limitPriceAdjustmentFactor: 1.3m)).SetArgDisplayNames("SPX bull call spread 6500/6600 2026-12-18");

                // Weekly: the SPXW root on the SPX index; the order goes to Alpaca as SPXW260925C..., not SPX260925C...
                var spxw = Symbol.CreateCanonicalOption(Symbol.Create("SPX", SecurityType.Index, Market.USA), "SPXW", Market.USA, null);
                yield return new TestCaseData(new ComboLimitOrderTestParameters(
                    OptionStrategies.BullCallSpread(spxw, leg1Strike: 6500m, leg2Strike: 6600m, new DateTime(2026, 9, 25)),
                    askPrice: 200m,
                    bidPrice: 0.05m,
                    limitPriceAdjustmentFactor: 1.3m)).SetArgDisplayNames("SPXW bull call spread 6500/6600 2026-09-25");
            }
        }

        [Test, TestCaseSource(nameof(ComboOrderParameters)), Explicit("Places a multi-leg order on the paper account: the strikes and the expiry must be listed contracts.")]
        public override void CancelComboOrders(ComboLimitOrderTestParameters parameters)
        {
            base.CancelComboOrders(parameters);
        }

        [Test, TestCaseSource(nameof(ComboOrderParameters)), Explicit("Places a multi-leg order on the paper account and changes its price until it fills: run it while the option market is open.")]
        public override void LongCombo(ComboLimitOrderTestParameters parameters)
        {
            base.LongCombo(parameters);

            // The opposite market combo closes both legs at once, so the teardown does not close them one leg at a time.
            PlaceOrderWaitForStatus(new ComboMarketOrderTestParameters(parameters).CreateShortOrder(GetDefaultQuantity()), OrderStatus.Filled, secondsTimeout: 120);
        }

        [Test, TestCaseSource(nameof(ComboOrderParameters)), Explicit("Places a multi-leg order on the paper account and changes its price until it fills: run it while the option market is open.")]
        public override void ShortCombo(ComboLimitOrderTestParameters parameters)
        {
            base.ShortCombo(parameters);

            // The opposite market combo closes both legs at once, so the teardown does not close them one leg at a time.
            PlaceOrderWaitForStatus(new ComboMarketOrderTestParameters(parameters).CreateLongOrder(GetDefaultQuantity()), OrderStatus.Filled, secondsTimeout: 120);
        }

        /// <summary>
        /// Provides the combo market order, its quantity and the number of open and close rounds to try.
        /// The paper account fills an order in parts only about 10% of the time, so the second case repeats the round trip until a partial fill is seen.
        /// </summary>
        private static IEnumerable<TestCaseData> ComboMarketOrderParameters
        {
            get
            {
                var canonical = Symbol.CreateCanonicalOption(Symbols.AAPL);
                var bullCallSpread = OptionStrategies.BullCallSpread(canonical, leg1Strike: 250m, leg2Strike: 260m, new DateTime(2026, 12, 18));
                yield return new TestCaseData(new ComboMarketOrderTestParameters(bullCallSpread), 1m, 1).SetArgDisplayNames("1 contract, 1 round");
                yield return new TestCaseData(new ComboMarketOrderTestParameters(bullCallSpread), 5m, 6).SetArgDisplayNames("5 contracts, up to 6 rounds until a partial fill");
            }
        }

        [Test, TestCaseSource(nameof(ComboMarketOrderParameters)), Explicit("Opens and closes a call spread with multi-leg market orders on the paper account: run it while the option market is open.")]
        public void PlaceComboMarketOrderFillsEveryLeg(ComboMarketOrderTestParameters parameters, decimal groupQuantity, int maxRounds)
        {
            var isPartialFillSeen = false;
            var filledQuantityByOrderId = new Dictionary<int, decimal>();
            EventHandler<List<OrderEvent>> onOrdersStatusChanged = (_, orderEvents) =>
            {
                foreach (var orderEvent in orderEvents)
                {
                    if (orderEvent.Status == OrderStatus.PartiallyFilled)
                    {
                        isPartialFillSeen = true;
                    }
                    filledQuantityByOrderId.TryGetValue(orderEvent.OrderId, out var filledQuantity);
                    filledQuantityByOrderId[orderEvent.OrderId] = filledQuantity + orderEvent.FillQuantity;
                }
            };
            Brokerage.OrdersStatusChanged += onOrdersStatusChanged;

            try
            {
                for (var round = 1; round <= maxRounds && !isPartialFillSeen; round++)
                {
                    Log.Trace($"COMBO MARKET ROUND {round} of {maxRounds}, quantity {groupQuantity}");

                    // The second combo is the opposite of the first one, so the paper account is left without a position.
                    var openOrders = PlaceOrderWaitForStatus(parameters.CreateLongOrder(groupQuantity), parameters.ExpectedStatus, secondsTimeout: 120);
                    var closeOrders = PlaceOrderWaitForStatus(parameters.CreateShortOrder(groupQuantity), parameters.ExpectedStatus, secondsTimeout: 120);

                    foreach (var order in openOrders.Concat(closeOrders))
                    {
                        Assert.That(filledQuantityByOrderId[order.Id], Is.EqualTo(order.Quantity), $"the fills of order {order.Id} do not add up to its quantity");
                    }
                }
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= onOrdersStatusChanged;
            }

            if (groupQuantity > 1 && !isPartialFillSeen)
            {
                Assert.Inconclusive($"No partial fill was seen in {maxRounds} rounds, run the test again.");
            }
        }

        [Test]
        public void PartialCryptoFill()
        {
            var parameters = new MarketOrderTestParameters(Symbol.Create("XRPUSD", SecurityType.Crypto, Market.USA));

            PlaceOrderWaitForStatus(parameters.CreateLongOrder(2000), parameters.ExpectedStatus);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void CancelOrders(OrderTestParameters parameters)
        {
            base.CancelOrders(parameters);
        }

        [Test, TestCaseSource(nameof(CryptoOrderParameters))]
        public void CancelOrdersCrypto(OrderTestParameters parameters)
        {
            base.CancelOrders(parameters);
        }

        [Test, TestCaseSource(nameof(OptionOrderParameters))]
        public void CancelOrdersOption(OrderTestParameters parameters)
        {
            base.CancelOrders(parameters);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void LongFromZero(OrderTestParameters parameters)
        {
            base.LongFromZero(parameters);
        }

        [Test, TestCaseSource(nameof(CryptoOrderParameters))]
        public void LongFromZeroCrypto(OrderTestParameters parameters)
        {
            base.LongFromZero(parameters);
        }

        [Test, TestCaseSource(nameof(OptionOrderParameters))]
        public void LongFromZeroOption(OrderTestParameters parameters)
        {
            base.LongFromZero(parameters);
        }

        [TestCase(100)]
        public void PlaceLongThenShortMarketOrderMultipleTime(int amountOfTrade)
        {
            var GLD = Symbol.Create("GLD", SecurityType.Equity, Market.USA);
            var parameters = new MarketOrderTestParameters(GLD);
            var resetEvent = new ManualResetEvent(false);

            Brokerage.OrdersStatusChanged += (object _, List<OrderEvent> orderEvents) =>
            {
                var orderEvent = orderEvents[0];

                if (orderEvent.Status == OrderStatus.Filled)
                {
                    resetEvent.Set();
                }
            };

            var switcher = default(bool);
            do
            {
                if (!switcher)
                {
                    switcher = true;
                    PlaceOrderWaitForStatus(parameters.CreateLongOrder(100), parameters.ExpectedStatus);
                }
                else
                {
                    switcher = false;
                    PlaceOrderWaitForStatus(parameters.CreateShortMarketOrder(100), parameters.ExpectedStatus);
                }

                resetEvent.WaitOne(TimeSpan.FromSeconds(60));
                resetEvent.Reset();

            } while (amountOfTrade-- > 0);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void CloseFromLong(OrderTestParameters parameters)
        {
            base.CloseFromLong(parameters);
        }

        [Test, TestCaseSource(nameof(OptionOrderParameters))]
        public void CloseFromLongOption(OrderTestParameters parameters)
        {
            base.CloseFromLong(parameters);
        }

        [Test, TestCaseSource(nameof(CryptoOrderParameters))]
        public void CloseFromLongCrypto(OrderTestParameters parameters)
        {
            Log.Trace("");
            Log.Trace("CLOSE FROM LONG");
            Log.Trace("");
            PlaceOrderWaitForStatus(parameters.CreateLongMarketOrder(GetDefaultQuantity()), OrderStatus.Filled);

            Log.Trace("");
            Log.Trace("GET ACCOUNT HOLDINGS");
            Log.Trace("");
            foreach (var accountHolding in Brokerage.GetAccountHoldings())
            {
                if (SecurityProvider.TryGetValue(accountHolding.Symbol, out var holding))
                {
                    holding.Holdings.SetHoldings(accountHolding.AveragePrice, accountHolding.Quantity);
                }
            }

            // The crypto coin we just bought must also be reported by GetCashBalance as its base currency,
            // otherwise the daily cash sync would not find it and would zero the holding (issue #66).
            var baseCurrency = parameters.Symbol.Value[..^Currencies.USD.Length];
            Assert.IsTrue(Brokerage.GetCashBalance().Any(balance => balance.Currency == baseCurrency && balance.Amount > 0),
                $"{baseCurrency} coin balance should be included in GetCashBalance after buying {parameters.Symbol.Value}");

            var actualOrderQuantity = SecurityProvider[parameters.Symbol].Holdings.Quantity;

            PlaceOrderWaitForStatus(parameters.CreateShortOrder(actualOrderQuantity), parameters.ExpectedStatus);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void ShortFromZero(OrderTestParameters parameters)
        {
            base.ShortFromZero(parameters);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void CloseFromShort(OrderTestParameters parameters)
        {
            base.CloseFromShort(parameters);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void ShortFromLong(OrderTestParameters parameters)
        {
            base.ShortFromLong(parameters);
        }

        [Test, TestCaseSource(nameof(EquityOrderParameters))]
        public override void LongFromShort(OrderTestParameters parameters)
        {
            base.LongFromShort(parameters);
        }

        [Test]
        public void UpdateNotExistOrder()
        {
            var limitOrder = new LimitOrder(Symbol, 1, 2000m, DateTime.UtcNow);
            limitOrder.BrokerId.Add(Guid.NewGuid().ToString());
            Assert.IsFalse(Brokerage.UpdateOrder(limitOrder));
        }

        [Test]
        public void LookupSymbols()
        {
            var option = Symbol.CreateCanonicalOption(Symbols.AAPL);

            var options = (Brokerage as IDataQueueUniverseProvider).LookupSymbols(option, false).ToList();
            Assert.IsNotNull(options);
            Assert.True(options.Any());
            Assert.Greater(options.Count, 0);
            Assert.That(options.Distinct().ToList().Count, Is.EqualTo(options.Count));
        }

        [Test, TestCaseSource(nameof(CryptoOrderParameters))]
        public void LongUpdateOrderCrypto(OrderTestParameters parameters)
        {
            Log.Trace("");
            Log.Trace("LONG UPDATE ORDER CRYPTO");
            Log.Trace("");

            var order = PlaceOrderWaitForStatus(parameters.CreateLongOrder(GetDefaultQuantity()), parameters.ExpectedStatus);

            if (parameters.ModifyUntilFilled)
            {
                ModifyOrderUntilFilled(order, parameters);
            }
        }

        [TestCase(OrderDirection.Buy)]
        [TestCase(OrderDirection.Sell)]
        [Explicit("Places a crypto limit order on the paper account that fills in parts, replaces it and delivers its trade updates a second time.")]
        public void UpdateOrderWhenReplacedOrderIsReplayedReportsItsFillOnce(OrderDirection direction)
        {
            // Arrange
            var (apiKey, apiKeySecret, _, accessToken) = AlpacaBrokerageTestHelpers.GetConfigParameters();
            // the same authentication as the brokerage
            AlpacaMarket.SecurityKey securityKey = string.IsNullOrEmpty(accessToken) ? new AlpacaMarket.SecretKey(apiKey, apiKeySecret) : new AlpacaMarket.OAuthKey(accessToken);
            using var streamingClient = AlpacaMarket.EnvironmentExtensions.GetAlpacaStreamingClient(AlpacaMarket.Environments.Paper, securityKey);
            var tradeUpdates = new ConcurrentQueue<AlpacaMarket.ITradeUpdate>();
            streamingClient.OnTradeUpdate += tradeUpdates.Enqueue;
            _orderStreamLoginRateGate.WaitToProceed();
            Assert.That(streamingClient.ConnectAndAuthenticateAsync().SynchronouslyAwaitTaskResult(), Is.EqualTo(AlpacaMarket.AuthStatus.Authorized));

            // The paper account fills a crypto order level by level of its order book. A small market order shows the price of
            // the first level, and a limit order at that price for more than the level holds fills in part and waits.
            var symbol = Symbol.Create("SOLUSD", SecurityType.Crypto, Market.USA);
            var sign = direction == OrderDirection.Buy ? 1 : -1;
            if (direction == OrderDirection.Sell)
            {
                // Alpaca takes its fee out of the coins of a buy, so the position is a little above what the test sells.
                PlaceOrderWaitForStatus(new MarketOrder(symbol, 62, DateTime.UtcNow));
            }
            var firstLevelOrder = PlaceOrderWaitForStatus(new MarketOrder(symbol, sign * 1, DateTime.UtcNow));
            var firstLevelPrice = OrderProvider.GetOrderTicket(firstLevelOrder.Id).OrderEvents.Last().FillPrice;
            var order = PlaceOrderWaitForStatus(new LimitOrder(symbol, sign * 60, firstLevelPrice, DateTime.UtcNow), OrderStatus.PartiallyFilled);
            var replacedBrokerageOrderId = new Guid(order.BrokerId[0]);

            // A limit far from the market keeps the replacing order open.
            var farLimitPrice = direction == OrderDirection.Buy ? firstLevelPrice / 2 : firstLevelPrice * 2;
            order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id, new UpdateOrderFields { LimitPrice = Math.Round(farLimitPrice, 2) }));
            Assert.That(Brokerage.UpdateOrder(order), Is.True, "Alpaca refused the update, the order may have filled first");
            // the second stream can lag behind the brokerage's, the replay needs both updates of the replaced order
            WaitForOrders(() => order.Status == OrderStatus.UpdateSubmitted
                && tradeUpdates.Any(tradeUpdate => tradeUpdate.Order.OrderId == replacedBrokerageOrderId && tradeUpdate.Event == TradeEvent.PartialFill)
                && tradeUpdates.Any(tradeUpdate => tradeUpdate.Order.OrderId == replacedBrokerageOrderId && tradeUpdate.Event == TradeEvent.Replaced), "the order replaced");
            var orderTicket = OrderProvider.GetOrderTicket(order.Id);
            var filledQuantity = orderTicket.QuantityFilled;

            // Act
            Log.Trace("REPLAY THE TRADE UPDATES OF THE REPLACED ORDER");
            foreach (var tradeUpdate in tradeUpdates)
            {
                if (tradeUpdate.Order.OrderId == replacedBrokerageOrderId)
                {
                    AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);
                }
            }

            // Assert
            Assert.That(orderTicket.QuantityFilled, Is.EqualTo(filledQuantity), "the fill of the replaced order was booked a second time");
        }

        private static IEnumerable<TestCaseData> MarketOpenCloseOrderTypeParameters
        {
            get
            {
                var symbol = Symbols.AAPL;
                yield return new TestCaseData(new MarketOnOpenOrder(symbol, 1m, DateTime.UtcNow), !symbol.IsMarketOpen(DateTime.UtcNow, false));
                yield return new TestCaseData(new MarketOnCloseOrder(symbol, 1m, DateTime.UtcNow), symbol.IsMarketOpen(DateTime.UtcNow, false));
            }
        }

        [TestCaseSource(nameof(MarketOpenCloseOrderTypeParameters))]
        public void PlaceMarketOpenCloseOrder(Order order, bool marketIsOpen)
        {
            Log.Trace($"PLACE {order.Type} ORDER TEST");

            var submittedResetEvent = new AutoResetEvent(false);
            var invalidResetEvent = new AutoResetEvent(false);

            OrderProvider.Add(order);

            Brokerage.OrdersStatusChanged += (_, orderEvents) =>
            {
                var orderEvent = orderEvents[0];

                Log.Trace("");
                Log.Trace($"{nameof(PlaceMarketOpenCloseOrder)}.OrderEvent.Status: {orderEvent.Status}");
                Log.Trace("");

                if (orderEvent.Status == OrderStatus.Submitted)
                {
                    submittedResetEvent.Set();
                }
                else if (orderEvent.Status == OrderStatus.Invalid)
                {
                    invalidResetEvent.Set();
                }
            };



            if (marketIsOpen)
            {
                Assert.IsTrue(Brokerage.PlaceOrder(order));

                if (!submittedResetEvent.WaitOne(TimeSpan.FromSeconds(5)))
                {
                    Assert.Fail($"{nameof(PlaceMarketOpenCloseOrder)}: the brokerage doesn't return {OrderStatus.Submitted}");
                }

                var openOrders = Brokerage.GetOpenOrders();

                Assert.IsNotEmpty(openOrders);
                Assert.That(openOrders.Count, Is.EqualTo(1));
                Assert.That(openOrders[0].Type, Is.EqualTo(order.Type));
                Assert.IsTrue(Brokerage.CancelOrder(order));
            }
            else
            {
                Assert.IsTrue(Brokerage.PlaceOrder(order));

                if (!invalidResetEvent.WaitOne(TimeSpan.FromSeconds(5)))
                {
                    Assert.Fail($"{nameof(PlaceMarketOpenCloseOrder)}: the brokerage doesn't return {OrderStatus.Invalid}");
                }
            }
        }


        private static IEnumerable<OrderTestParameters> OrdersParameters
        {
            get
            {
                var symbol = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
                var orderProperties = new AlpacaOrderProperties() { OutsideRegularTradingHours = true };

                yield return new MarketOrderTestParameters(symbol, properties: orderProperties);
                yield return new LimitOrderTestParameters(symbol, 250m, 150m, properties: orderProperties);
                yield return new StopMarketOrderTestParameters(symbol, 250m, 150m, properties: orderProperties);
                yield return new StopLimitOrderTestParameters(symbol, 250m, 150m, properties: orderProperties);
            }
        }

        private static IEnumerable<TimeInForce> TimeInForceCases
        {
            get
            {
                yield return TimeInForce.Day;
                yield return TimeInForce.GoodTilCanceled;
                yield return TimeInForce.GoodTilDate(DateTime.UtcNow.AddDays(7)); // Not supported whatsoever
            }
        }

        [Test]
        public void CannotPlaceOutsideRegularHoursOrder(
            [ValueSource(nameof(OrdersParameters))] OrderTestParameters ordersParameters,
            [ValueSource(nameof(TimeInForceCases))] TimeInForce timeInForce)
        {
            if (ordersParameters is LimitOrderTestParameters && timeInForce is DayTimeInForce or GoodTilCanceledTimeInForce)
            {
                Assert.Ignore("Limit orders with Day or GoodTilCanceled time in force are allowed outside regular trading hours.");
            }

            var order = ordersParameters.CreateLongOrder(GetDefaultQuantity());
            order.Properties.TimeInForce = timeInForce;

            var invalidOrderEvent = new AutoResetEvent(false);
            Brokerage.OrdersStatusChanged += (_, orderEvents) =>
            {
                var orderEvent = orderEvents[0];
                if (orderEvent.Status == OrderStatus.Invalid)
                {
                    Console.WriteLine(orderEvent.ToString());
                    invalidOrderEvent.Set();
                }
            };

            OrderProvider.Add(order);
            Assert.IsTrue(Brokerage.PlaceOrder(order));
            Assert.IsTrue(invalidOrderEvent.WaitOne(TimeSpan.FromSeconds(5)));
        }

        [Test]
        public void PlaceOutsideRegularHoursLimitOrders()
        {
            var symbol = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
            var orderProperties = new AlpacaOrderProperties()
            {
                OutsideRegularTradingHours = true,
                TimeInForce = TimeInForce.Day
            };
            var limitOrder = new LimitOrder(symbol, 1, 190m, DateTime.UtcNow, properties: orderProperties);

            var submittedOrderEvent = new AutoResetEvent(false);
            Brokerage.OrdersStatusChanged += (_, orderEvents) =>
            {
                var orderEvent = orderEvents[0];
                if (orderEvent.Status == OrderStatus.Submitted)
                {
                    Console.WriteLine(orderEvent.ToString());
                    submittedOrderEvent.Set();
                }
            };

            OrderProvider.Add(limitOrder);
            Assert.IsTrue(Brokerage.PlaceOrder(limitOrder));
            Assert.IsTrue(submittedOrderEvent.WaitOne(TimeSpan.FromSeconds(5)));
        }

        [Test]
        public void HandleTradeUpdateNormalCase()
        {
            // pending_new -> new -> partial_fill -> fill
            // the same to all trade updates
            var orderId = Guid.NewGuid();

            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);

            var tradeUpdates = new List<TestTradeUpdate>(4)
            {
                new(TradeEvent.PendingNew, null, new TestOrder(orderId)),
                new(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId)),
                new(TradeEvent.PartialFill, Guid.NewGuid(), new TestOrder(orderId, 1, OrderSide.Buy)),
                new(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 3, OrderSide.Buy))
            };

            foreach (var tradeUpdate in tradeUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);

                switch (tradeUpdate.Event)
                {
                    case TradeEvent.PendingNew:
                    case TradeEvent.New:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                    case TradeEvent.PartialFill:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId].Count);
                        break;
                    case TradeEvent.Fill:
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                }
            }
        }

        [Test]
        public void HandleTradeUpdateMatchesComboLegsByTheirContracts()
        {
            var orderId = Guid.NewGuid();
            var expiry = new DateTime(2027, 3, 19);
            // the contract of an unmapped GOOG's leg reads back as the mapped GOOG's option, another SID
            var unmappedGOOG = new Symbol(SecurityIdentifier.GenerateEquity("GOOG", Market.USA, mapSymbol: false), "GOOG");
            var unmappedLeg = Symbol.CreateOption(unmappedGOOG, Market.USA, OptionStyle.American, OptionRight.Call, 290m, expiry);
            var mappedLeg = Symbol.CreateOption(Symbol.Create("GOOG", SecurityType.Equity, Market.USA), Market.USA, OptionStyle.American, OptionRight.Call, 300m, expiry);
            var groupOrderManager = new GroupOrderManager(2, 2);
            var orders = new[] { new ComboMarketOrder(unmappedLeg, 2, DateTime.UtcNow, groupOrderManager), new ComboMarketOrder(mappedLeg, -2, DateTime.UtcNow, groupOrderManager) };
            foreach (var order in orders)
            {
                order.BrokerId.Add(orderId.ToString());
                OrderProvider.Add(order);
                groupOrderManager.OrderIds.Add(order.Id);
            }

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> events) => orderEvents.AddRange(events);
            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.New, null, new TestOrder(orderId) { OrderClass = OrderClass.MultiLegOptions }));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, null, new TestOrder(orderId, 1)
                {
                    OrderClass = OrderClass.MultiLegOptions,
                    Quantity = 2,
                    Legs =
                    [
                        new TestOrder(Guid.NewGuid(), 1, OrderSide.Buy, AssetClass.UsOption) { Symbol = "GOOG270319C00290000", Quantity = 2, AverageFillPrice = 10m },
                        new TestOrder(Guid.NewGuid(), 1, OrderSide.Sell, AssetClass.UsOption) { Symbol = "GOOG270319C00300000", Quantity = 2, AverageFillPrice = 8m }
                    ]
                }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
                AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.TryRemove(orderId, out _);
            }

            var fills = orderEvents.Where(orderEvent => orderEvent.Status == OrderStatus.PartiallyFilled).ToList();
            Assert.AreEqual(2, fills.Count);
            Assert.AreEqual(1, fills.Single(fill => fill.Symbol == unmappedLeg).FillQuantity);
            Assert.AreEqual(-1, fills.Single(fill => fill.Symbol == mappedLeg).FillQuantity);
        }

        [Test]
        public void HandleTradeUpdateHandleExpiredOrder()
        {
            // pending_new -> new -> expired
            // the same to all trade updates
            var orderId = Guid.NewGuid();

            var aop = new AlpacaOrderProperties()
            {
                TimeInForce = TimeInForce.Day
            };

            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default, properties: aop);
            order.BrokerId.Add(orderId.ToString());

            OrderProvider.Add(order);

            var tradeUpdates = new List<TestTradeUpdate>()
            {
                new(TradeEvent.PendingNew, null, new TestOrder(orderId)),
                new(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId))
            };

            var expiredExecutionId_1 = Guid.NewGuid();
            var expired_1 = new TestTradeUpdate(TradeEvent.Expired, expiredExecutionId_1, new TestOrder(orderId, 1));

            tradeUpdates.Add(expired_1);
            tradeUpdates.Add(expired_1);

            var orderWasCancelled = false;
            var cancelledCounter = 0;
            void HandleTradeUpdateHandleExpiredOrder(object _, List<OrderEvent> oes)
            {
                var oe = oes[0];
                switch (oe.Status)
                {
                    case OrderStatus.Canceled:
                        orderWasCancelled = true;
                        cancelledCounter += 1;
                        Assert.True(oe.Message.Contains("The order was canceled by the brokerage.", StringComparison.InvariantCultureIgnoreCase));
                        break;
                }
            }

            Brokerage.OrdersStatusChanged += HandleTradeUpdateHandleExpiredOrder;

            foreach (var tradeUpdate in tradeUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);

                switch (tradeUpdate.Event)
                {
                    case TradeEvent.PendingNew:
                    case TradeEvent.New:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                    case TradeEvent.Expired when tradeUpdate.ExecutionId.Equals(expiredExecutionId_1):
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                }
            }

            Brokerage.OrdersStatusChanged -= HandleTradeUpdateHandleExpiredOrder;

            Assert.True(orderWasCancelled);
            Assert.AreEqual(1, cancelledCounter);
            Assert.AreEqual(OrderStatus.Canceled, order.Status);
        }

        [Test]
        public void HandleTradeUpdateShouldSkipDuplication()
        {
            // pending_new -> new -> partial_fill -> fill
            // the same to all trade updates
            var orderId = Guid.NewGuid();

            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());

            OrderProvider.Add(order);

            var tradeUpdates = new List<TestTradeUpdate>()
            {
                new(TradeEvent.PendingNew, null, new TestOrder(orderId)),
                new(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId))
            };

            var partialFillExecutionId_1 = Guid.NewGuid();
            var partialFill_1 = new TestTradeUpdate(TradeEvent.PartialFill, partialFillExecutionId_1, new TestOrder(orderId, 1, OrderSide.Buy));

            tradeUpdates.Add(partialFill_1);
            tradeUpdates.Add(partialFill_1);

            var partialFillExecutionId_2 = Guid.NewGuid();
            var partialFill_2 = new TestTradeUpdate(TradeEvent.PartialFill, partialFillExecutionId_2, new TestOrder(orderId, 2, OrderSide.Buy));

            tradeUpdates.Add(partialFill_2);
            tradeUpdates.Add(partialFill_2);

            var fillExecutionId = Guid.NewGuid();
            var fill = new TestTradeUpdate(TradeEvent.Fill, fillExecutionId, new TestOrder(orderId, 3, OrderSide.Buy));

            tradeUpdates.Add(fill);
            tradeUpdates.Add(fill);

            foreach (var tradeUpdate in tradeUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);

                switch (tradeUpdate.Event)
                {
                    case TradeEvent.PendingNew:
                    case TradeEvent.New:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                    case TradeEvent.PartialFill when tradeUpdate.ExecutionId.Equals(partialFillExecutionId_1):
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId].Count);
                        break;
                    case TradeEvent.PartialFill when tradeUpdate.ExecutionId.Equals(partialFillExecutionId_2):
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        Assert.AreEqual(2, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId].Count);
                        break;
                    case TradeEvent.Fill when tradeUpdate.ExecutionId.Equals(fillExecutionId):
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                }
            }
        }

        [Test]
        public void HandleTradeUpdateShouldSkipCanceledDuplication()
        {
            // pending_new -> new -> partial_fill -> fill
            // the same to all trade updates
            var orderId = Guid.NewGuid();

            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);

            var tradeUpdates = new List<TestTradeUpdate>()
            {
                new(TradeEvent.PendingNew, null, new TestOrder(orderId)),
                new(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId))
            };

            var pendingCancelExecutionId = Guid.NewGuid();
            var pendingCancel = new TestTradeUpdate(TradeEvent.PendingCancel, pendingCancelExecutionId, new TestOrder(orderId, 1));

            tradeUpdates.Add(pendingCancel);
            tradeUpdates.Add(pendingCancel);

            var cancelExecutionId = Guid.NewGuid();
            var cancel = new TestTradeUpdate(TradeEvent.Canceled, cancelExecutionId, new TestOrder(orderId, 1));

            tradeUpdates.Add(cancel);
            tradeUpdates.Add(cancel);

            foreach (var tradeUpdate in tradeUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);

                switch (tradeUpdate.Event)
                {
                    case TradeEvent.PendingNew:
                    case TradeEvent.New:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId].Count);
                        break;
                    case TradeEvent.PendingCancel:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId].Count);
                        break;
                    case TradeEvent.Canceled:
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                }
            }
        }

        [Test]
        public void HandleTradeUpdateShouldSkipUpdateDuplication()
        {
            // pending_new -> new -> replaced -> canceled
            // the same to all trade updates
            var orderId = Guid.NewGuid();

            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);

            // Call: GetOpenOrders() has added already order
            AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId] = [];

            var tradeUpdates = new List<TestTradeUpdate>()
            {
            };

            // Call: UpdateOrder
            var oldOrderId = orderId;
            orderId = Guid.NewGuid();
            order.BrokerId.Add(orderId.ToString());

            var replacedExecutionId = Guid.NewGuid();
            var replaced = new TestTradeUpdate(TradeEvent.Replaced, replacedExecutionId, new TestOrder(oldOrderId, 0) { ReplacedByOrderId = orderId });

            tradeUpdates.Add(replaced);
            tradeUpdates.Add(replaced);

            var pendingCancelExecutionId = Guid.NewGuid();
            var pendingCancel = new TestTradeUpdate(TradeEvent.PendingCancel, pendingCancelExecutionId, new TestOrder(orderId, 1));

            tradeUpdates.Add(pendingCancel);
            tradeUpdates.Add(pendingCancel);

            var cancelExecutionId = Guid.NewGuid();
            var cancel = new TestTradeUpdate(TradeEvent.Canceled, cancelExecutionId, new TestOrder(orderId, 1));

            tradeUpdates.Add(cancel);
            tradeUpdates.Add(cancel);

            foreach (var tradeUpdate in tradeUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);

                switch (tradeUpdate.Event)
                {
                    case TradeEvent.Replaced:
                        Assert.AreEqual(1, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId[orderId].Count);
                        break;
                    case TradeEvent.Canceled:
                        Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
                        break;
                }
            }
        }

        [Test]
        public void HandleTradeUpdateShouldSkipFillDuplicationWithReplayedNew()
        {
            // Alpaca replay scenario: pending_new -> new -> fill, then the same new + fill
            // are redelivered with identical execution_ids. Only one Filled OrderEvent should
            // be emitted regardless of how many times the new/fill pair is replayed.
            var orderId = Guid.NewGuid();

            var order = new MarketOrder(Symbols.AAPL, -967m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);

            var newExecutionId = Guid.NewGuid();
            var fillExecutionId = Guid.NewGuid();

            var pendingNew = new TestTradeUpdate(TradeEvent.PendingNew, null, new TestOrder(orderId));
            var newUpdate = new TestTradeUpdate(TradeEvent.New, newExecutionId, new TestOrder(orderId));
            var fill = new TestTradeUpdate(TradeEvent.Fill, fillExecutionId, new TestOrder(orderId, 967, OrderSide.Sell));

            var tradeUpdates = new List<TestTradeUpdate>
            {
                pendingNew,
                newUpdate,
                fill,
                newUpdate,
                fill,
                newUpdate,
                fill,
            };

            var filledCounter = 0;
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                if (oes[0].Status == OrderStatus.Filled)
                {
                    filledCounter += 1;
                }
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                foreach (var tradeUpdate in tradeUpdates)
                {
                    AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);
                }
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.AreEqual(1, filledCounter);
            Assert.AreEqual(0, AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId.Count);
        }

        [Test]
        public void HandleTradeUpdateWhenFillFollowsExpiredEmitsFilled()
        {
            // Arrange
            // Alpaca reported a market-on-close order expired and filled it 15 seconds later in the closing auction,
            // then replayed the fill. Lean books the fill on the canceled order once.
            var orderId = Guid.NewGuid();

            var order = new MarketOnCloseOrder(Symbols.AAPL, -100m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);

            // Lean holds the 100 shares the order sells
            SecurityProvider.GetSecurity(order.Symbol).Holdings.SetHoldings(100m, 100m);

            var fill = new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 100, OrderSide.Sell)) { Price = 109.26m };
            var tradeUpdates = new List<TestTradeUpdate>
            {
                new(TradeEvent.PendingNew, null, new TestOrder(orderId)),
                new(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId)),
                new(TradeEvent.Expired, null, new TestOrder(orderId)),
                fill,
                fill
            };

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            // Act
            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                foreach (var tradeUpdate in tradeUpdates)
                {
                    AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);
                }
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            // Assert
            Assert.That(orderEvents, Has.Count.EqualTo(2));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.Canceled));
            Assert.That(orderEvents[1].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[1].FillQuantity, Is.EqualTo(-100m));
            Assert.That(orderEvents[1].FillPrice, Is.EqualTo(109.26m));
            Assert.That(order.Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(SecurityProvider.GetSecurity(order.Symbol).Holdings.Quantity, Is.Zero);
            Assert.That(AlpacaBrokerage._duplicationExecutionOrderIdByBrokerageOrderId, Is.Empty);
        }

        [TestCase(TradeEvent.Fill, 3, 2)]
        [TestCase(TradeEvent.PartialFill, 2, 1)]
        public void HandleTradeUpdateWhenOrderPartiallyFilledBeforeRestartReportsOnlyNewQuantity(TradeEvent incomingTradeEvent, decimal cumulativeFilledQuantity, decimal expectedFillQuantity)
        {
            // the order comes back through GetOpenOrders after a restart, the quantity Alpaca filled before it is already in the holdings
            var orderId = Guid.NewGuid();
            var filledQuantityBeforeRestart = 1m;
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateLimitOrder(orderId, filledQuantityBeforeRestart), out var leanOrders), Is.True);
            Assert.That(leanOrders[0].Status, Is.EqualTo(OrderStatus.PartiallyFilled));
            OrderProvider.Add(leanOrders[0]);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(incomingTradeEvent, Guid.NewGuid(), new TestOrder(orderId, cumulativeFilledQuantity, OrderSide.Buy) { Quantity = 3m }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(1));
            Assert.That(orderEvents[0].Status, Is.EqualTo(incomingTradeEvent == TradeEvent.Fill ? OrderStatus.Filled : OrderStatus.PartiallyFilled));
            Assert.That(orderEvents[0].FillQuantity, Is.EqualTo(expectedFillQuantity));

            AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Canceled, Guid.NewGuid(), new TestOrder(orderId, cumulativeFilledQuantity, OrderSide.Buy) { Quantity = 3m }));
        }

        [Test]
        public void HandleTradeUpdateWhenOrderPartiallyFilledBeforeRestartReportsEachLaterFillOnce()
        {
            // the order comes back with 1 of 3 filled, Alpaca replays that execution, then fills the rest in two steps
            var orderId = Guid.NewGuid();
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateLimitOrder(orderId, 1m), out var leanOrders), Is.True);
            OrderProvider.Add(leanOrders[0]);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), new TestOrder(orderId, 1m, OrderSide.Buy) { Quantity = 3m }));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), new TestOrder(orderId, 2m, OrderSide.Buy) { Quantity = 3m }));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 3m, OrderSide.Buy) { Quantity = 3m }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(2));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.PartiallyFilled));
            Assert.That(orderEvents[0].FillQuantity, Is.EqualTo(1m));
            Assert.That(orderEvents[1].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[1].FillQuantity, Is.EqualTo(1m));
        }

        [Test]
        public void HandleTradeUpdateWhenOrderReadBackOlderThanTheStreamKeepsTheNewerFilledQuantity()
        {
            // a fill landed while the open orders were being read: the stream saw 2 filled before the reply came back with 1
            var orderId = Guid.NewGuid();
            AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), CreateLimitOrder(orderId, 2m)));
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateLimitOrder(orderId, 1m), out var leanOrders), Is.True);
            OrderProvider.Add(leanOrders[0]);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 3m, OrderSide.Buy) { Quantity = 3m }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(1));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[0].FillQuantity, Is.EqualTo(1m));
        }

        [Test]
        public void HandleTradeUpdateWhenOrderPartiallyFilledBeforeRestartIsReplacedReportsOnlyNewQuantity()
        {
            // the order comes back with 1 of 3 filled, Lean re-prices it, and the fill comes under the id of the replacing order
            var orderId = Guid.NewGuid();
            var replacedByOrderId = Guid.NewGuid();
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateLimitOrder(orderId, 1m), out var leanOrders), Is.True);
            var order = leanOrders[0];
            // UpdateOrder adds the id of the replacing order before the replaced update arrives
            order.BrokerId.Add(replacedByOrderId.ToString());
            OrderProvider.Add(order);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Replaced, Guid.NewGuid(), new TestOrder(orderId, 1m, OrderSide.Buy) { Quantity = 3m, ReplacedByOrderId = replacedByOrderId }));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(replacedByOrderId, 3m, OrderSide.Buy) { Quantity = 3m }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(2));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.UpdateSubmitted));
            Assert.That(orderEvents[1].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[1].FillQuantity, Is.EqualTo(2m));
        }

        [Test]
        public void HandleTradeUpdateWhenReplacedOrderIsReplayedReportsItsFillOnce()
        {
            // Arrange
            // the trade updates of a paper order: a buy limit of 60 SOL filled 13.0043, then Lean re-priced it and Alpaca replaced it
            var orderId = new Guid("a81d6aa0-fde4-4373-85c5-3146e359c071");
            var replacedByOrderId = new Guid("c71397cd-34ae-4a14-81ed-ce147303b15d");
            var order = new LimitOrder(Symbol.Create("SOLUSD", SecurityType.Crypto, Market.USA), 60m, 72.191m, default);
            order.BrokerId.Add(orderId.ToString());
            // UpdateOrder adds the id of the replacing order before the replaced update arrives
            order.BrokerId.Add(replacedByOrderId.ToString());
            OrderProvider.Add(order);

            var openOrder = new TestOrder(orderId, 0m, OrderSide.Buy, AssetClass.Crypto) { Symbol = "SOL/USD", Quantity = 60m };
            var partiallyFilledOrder = openOrder with { FilledQuantity = 13.0043m, AverageFillPrice = 72.191m };
            var replacedOrder = partiallyFilledOrder with { ReplacedByOrderId = replacedByOrderId };
            var replacedOrderUpdates = new List<TestTradeUpdate>
            {
                new(TradeEvent.PendingNew, null, openOrder),
                new(TradeEvent.New, new Guid("64a2f454-36fd-4f09-9755-ce76bb149df8"), openOrder),
                new(TradeEvent.PartialFill, new Guid("36dc22d3-561c-4462-b666-fd63a4b25e14"), partiallyFilledOrder) { Price = 72.191m },
                new(TradeEvent.PendingReplace, new Guid("08ff8b75-102f-4cb4-bf92-adb3520a0e41"), replacedOrder),
                new(TradeEvent.Replaced, new Guid("356e48dd-a8de-4925-ac79-629d2e5f4924"), replacedOrder)
            };
            foreach (var tradeUpdate in replacedOrderUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);
            }
            var orderTicket = OrderProvider.GetOrderTicket(order.Id);

            // Act
            foreach (var tradeUpdate in replacedOrderUpdates)
            {
                AlpacaBrokerage.HandleTradeUpdate(tradeUpdate);
            }

            // Assert
            Assert.That(orderTicket.QuantityFilled, Is.EqualTo(13.0043m));

            var replacingOrder = partiallyFilledOrder with { OrderId = replacedByOrderId, ReplacesOrderId = orderId };
            AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Canceled, new Guid("d02021f2-7c1e-4a0b-9c5a-50f55afd85af"), replacingOrder));
        }

        [Test]
        public void HandleTradeUpdateWhenReplacedOrderIsReplayedAfterReplacingOrderFilledReportsOnlyNewFills()
        {
            // A fills 1 of 3 and is replaced by B, B fills another one, then updates of A come again before B fills the last one
            var orderId = Guid.NewGuid();
            var replacedByOrderId = Guid.NewGuid();
            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());
            // UpdateOrder adds the id of the replacing order before the replaced update arrives
            order.BrokerId.Add(replacedByOrderId.ToString());
            OrderProvider.Add(order);

            var executionId = Guid.NewGuid();
            var newUpdate = new TestTradeUpdate(TradeEvent.New, Guid.NewGuid(), CreateLimitOrder(orderId, 0m));
            var partialFillUpdate = new TestTradeUpdate(TradeEvent.PartialFill, executionId, CreateLimitOrder(orderId, 1m));
            var replacedUpdate = new TestTradeUpdate(TradeEvent.Replaced, Guid.NewGuid(), CreateLimitOrder(orderId, 1m) with { ReplacedByOrderId = replacedByOrderId });

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(newUpdate);
                AlpacaBrokerage.HandleTradeUpdate(partialFillUpdate);
                AlpacaBrokerage.HandleTradeUpdate(replacedUpdate);
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), CreateLimitOrder(replacedByOrderId, 2m)));

                // the new and replaced updates of A, then its new and partial fill
                AlpacaBrokerage.HandleTradeUpdate(newUpdate);
                AlpacaBrokerage.HandleTradeUpdate(replacedUpdate);
                AlpacaBrokerage.HandleTradeUpdate(newUpdate);
                AlpacaBrokerage.HandleTradeUpdate(partialFillUpdate);

                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), CreateLimitOrder(replacedByOrderId, 3m)));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            var fills = orderEvents.Where(orderEvent => orderEvent.FillQuantity != 0).ToList();
            Assert.That(fills.Select(orderEvent => orderEvent.FillQuantity), Is.EqualTo(new[] { 1m, 1m, 1m }));
            Assert.That(fills[^1].Status, Is.EqualTo(OrderStatus.Filled));
        }

        [TestCase(OrderSide.Buy)]
        [TestCase(OrderSide.Sell)]
        public void HandleTradeUpdateWhenReplacingOrderIsSeenBeforeLastFillOfReplacedOrderReportsOnlyNewQuantity(OrderSide orderSide)
        {
            // A fills 1 of 3; B, which replaces A, is read with that fill before A fills another one and is replaced
            var orderId = Guid.NewGuid();
            var replacedByOrderId = Guid.NewGuid();
            var sign = orderSide == OrderSide.Buy ? 1m : -1m;
            var order = new LimitOrder(Symbols.AAPL, sign * 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());
            order.BrokerId.Add(replacedByOrderId.ToString());
            OrderProvider.Add(order);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.New, Guid.NewGuid(), CreateLimitOrder(orderId, 0m, orderSide)));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), CreateLimitOrder(orderId, 1m, orderSide)));
                // reading B, as for an order replaced outside Lean, keeps its filled quantity
                Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateLimitOrder(replacedByOrderId, 1m, orderSide), out _), Is.True);
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), CreateLimitOrder(orderId, 2m, orderSide)));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Replaced, Guid.NewGuid(), CreateLimitOrder(orderId, 2m, orderSide) with { ReplacedByOrderId = replacedByOrderId }));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), CreateLimitOrder(replacedByOrderId, 3m, orderSide)));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            var fills = orderEvents.Where(orderEvent => orderEvent.FillQuantity != 0).ToList();
            Assert.That(fills.Select(orderEvent => orderEvent.FillQuantity), Is.EqualTo(new[] { sign, sign, sign }));
        }

        [Test]
        public void HandleTradeUpdateWhenFillFollowsExpiredAfterPartialFillReportsOnlyNewQuantity()
        {
            // a market-on-close sell of 100 filled 40 before Alpaca reported it expired, then filled the rest in the closing auction
            var orderId = Guid.NewGuid();
            var order = new MarketOnCloseOrder(Symbols.AAPL, -100m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId)));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), new TestOrder(orderId, 40m, OrderSide.Sell)));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Expired, null, new TestOrder(orderId)));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 100m, OrderSide.Sell)));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(3));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.PartiallyFilled));
            Assert.That(orderEvents[0].FillQuantity, Is.EqualTo(-40m));
            Assert.That(orderEvents[1].Status, Is.EqualTo(OrderStatus.Canceled));
            Assert.That(orderEvents[2].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[2].FillQuantity, Is.EqualTo(-60m));
        }

        [Test]
        public void HandleTradeUpdateWhenOrderPlacedInSessionReportsWholeQuantity()
        {
            // new -> fill: nothing filled before, the whole cumulative quantity is new
            var orderId = Guid.NewGuid();
            var order = new LimitOrder(Symbols.AAPL, 3m, 1m, default);
            order.BrokerId.Add(orderId.ToString());
            OrderProvider.Add(order);
            AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.New, Guid.NewGuid(), new TestOrder(orderId)));

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 3m, OrderSide.Buy) { Quantity = 3m }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(1));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[0].FillQuantity, Is.EqualTo(3m));
        }

        [TestCase(TradeEvent.Fill, 5, 3)]
        [TestCase(TradeEvent.PartialFill, 4, 2)]
        public void HandleTradeUpdateWhenComboOrderPartiallyFilledBeforeRestartReportsOnlyNewQuantityPerLeg(TradeEvent incomingTradeEvent, decimal cumulativeFilledQuantity, decimal expectedFillQuantity)
        {
            // the spread comes back through GetOpenOrders after a restart, the spreads Alpaca filled before it are in the holdings of both legs
            var orderId = Guid.NewGuid();
            var buyLegId = Guid.NewGuid();
            var sellLegId = Guid.NewGuid();
            var filledQuantityBeforeRestart = 2m;
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, filledQuantityBeforeRestart), out var leanOrders), Is.True);
            Assert.That(leanOrders, Has.Count.EqualTo(2));
            foreach (var leanOrder in leanOrders)
            {
                Assert.That(leanOrder.Status, Is.EqualTo(OrderStatus.PartiallyFilled));
                OrderProvider.Add(leanOrder);
            }

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(incomingTradeEvent, null, CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, cumulativeFilledQuantity)));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(2));
            var expectedStatus = incomingTradeEvent == TradeEvent.Fill ? OrderStatus.Filled : OrderStatus.PartiallyFilled;
            var buyLegEvent = orderEvents.Single(orderEvent => orderEvent.OrderId == leanOrders[0].Id);
            Assert.That(buyLegEvent.Status, Is.EqualTo(expectedStatus));
            Assert.That(buyLegEvent.FillQuantity, Is.EqualTo(expectedFillQuantity));
            var sellLegEvent = orderEvents.Single(orderEvent => orderEvent.OrderId == leanOrders[1].Id);
            Assert.That(sellLegEvent.Status, Is.EqualTo(expectedStatus));
            Assert.That(sellLegEvent.FillQuantity, Is.EqualTo(-expectedFillQuantity));

            AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Canceled, Guid.NewGuid(), CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, cumulativeFilledQuantity)));
        }

        [Test]
        public void HandleTradeUpdateWhenComboOrderPartiallyFilledBeforeRestartIsReplacedReportsOnlyNewQuantityPerLeg()
        {
            // the spread comes back with 2 of 5 filled, Lean re-prices it, and the fill comes under the ids of the replacing order and its legs
            var orderId = Guid.NewGuid();
            var buyLegId = Guid.NewGuid();
            var sellLegId = Guid.NewGuid();
            var replacedByOrderId = Guid.NewGuid();
            var replacedByBuyLegId = Guid.NewGuid();
            var replacedBySellLegId = Guid.NewGuid();
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, 2m), out var leanOrders), Is.True);
            foreach (var leanOrder in leanOrders)
            {
                // UpdateOrder adds the id of the replacing order before the replaced update arrives
                leanOrder.BrokerId.Add(replacedByOrderId.ToString());
                OrderProvider.Add(leanOrder);
            }

            var replacedOrder = new TestOrder(orderId, 2m)
            {
                OrderClass = OrderClass.MultiLegOptions,
                ReplacedByOrderId = replacedByOrderId,
                Legs =
                [
                    new TestOrder(buyLegId, 2m, OrderSide.Buy, AssetClass.UsOption) { Symbol = "AAPL261218C00310000", ReplacedByOrderId = replacedByBuyLegId },
                    new TestOrder(sellLegId, 2m, OrderSide.Sell, AssetClass.UsOption) { Symbol = "AAPL261218C00320000", ReplacedByOrderId = replacedBySellLegId }
                ]
            };

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Replaced, Guid.NewGuid(), replacedOrder));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, null, CreateBullCallSpreadOrder(replacedByOrderId, replacedByBuyLegId, replacedBySellLegId, 5m)));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(4));
            Assert.That(orderEvents.Take(2).Select(orderEvent => orderEvent.Status), Is.All.EqualTo(OrderStatus.UpdateSubmitted));
            var buyLegEvent = orderEvents.Single(orderEvent => orderEvent.OrderId == leanOrders[0].Id && orderEvent.Status == OrderStatus.Filled);
            Assert.That(buyLegEvent.FillQuantity, Is.EqualTo(3m));
            var sellLegEvent = orderEvents.Single(orderEvent => orderEvent.OrderId == leanOrders[1].Id && orderEvent.Status == OrderStatus.Filled);
            Assert.That(sellLegEvent.FillQuantity, Is.EqualTo(-3m));
        }

        [Test]
        public void HandleTradeUpdateWhenComboOrderPartiallyFilledBeforeRestartPricesEachFillFromTheLegAverages()
        {
            // the buy leg comes back with 2 of 5 filled at 10, then fills 2 at 12 and 1 at 14, which Alpaca reports as averages of 11 and 11.6;
            // the sell leg comes back with 2 at 5, then fills 2 at 6 and 1 at 6, reported as averages of 5.5 and 5.6
            var orderId = Guid.NewGuid();
            var buyLegId = Guid.NewGuid();
            var sellLegId = Guid.NewGuid();
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, 2m, 10m, 5m), out var leanOrders), Is.True);
            foreach (var leanOrder in leanOrders)
            {
                OrderProvider.Add(leanOrder);
            }

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, null, CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, 4m, 11m, 5.5m)));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, null, CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, 5m, 11.6m, 5.6m)));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(4));
            var buyLegEvents = orderEvents.Where(orderEvent => orderEvent.OrderId == leanOrders[0].Id).ToList();
            Assert.That(buyLegEvents[0].FillQuantity, Is.EqualTo(2m));
            Assert.That(buyLegEvents[0].FillPrice, Is.EqualTo(12m));
            Assert.That(buyLegEvents[1].FillQuantity, Is.EqualTo(1m));
            Assert.That(buyLegEvents[1].FillPrice, Is.EqualTo(14m));
            var sellLegEvents = orderEvents.Where(orderEvent => orderEvent.OrderId == leanOrders[1].Id).ToList();
            Assert.That(sellLegEvents[0].FillQuantity, Is.EqualTo(-2m));
            Assert.That(sellLegEvents[0].FillPrice, Is.EqualTo(6m));
            Assert.That(sellLegEvents[1].FillQuantity, Is.EqualTo(-1m));
            Assert.That(sellLegEvents[1].FillPrice, Is.EqualTo(6m));
        }

        [Test]
        public void HandleTradeUpdateWhenOrderReadBackNewerThanTheStreamSkipsTheOlderUpdate()
        {
            // the account read showed 2 filled, then a stream update from before that read arrives with 1
            var orderId = Guid.NewGuid();
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateLimitOrder(orderId, 2m), out var leanOrders), Is.True);
            OrderProvider.Add(leanOrders[0]);

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), new TestOrder(orderId, 1m, OrderSide.Buy) { Quantity = 3m }));
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Fill, Guid.NewGuid(), new TestOrder(orderId, 3m, OrderSide.Buy) { Quantity = 3m }));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(1));
            Assert.That(orderEvents[0].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(orderEvents[0].FillQuantity, Is.EqualTo(1m));
        }

        [Test]
        public void HandleTradeUpdateWhenComboOrderReplacedWithoutLegIdsStillReportsUpdateSubmitted()
        {
            // a replaced update whose legs carry no replacing id must still reach Lean
            var orderId = Guid.NewGuid();
            var buyLegId = Guid.NewGuid();
            var sellLegId = Guid.NewGuid();
            var replacedByOrderId = Guid.NewGuid();
            Assert.That(AlpacaBrokerage.TryConvertToLeanOrders(CreateBullCallSpreadOrder(orderId, buyLegId, sellLegId, 2m), out var leanOrders), Is.True);
            foreach (var leanOrder in leanOrders)
            {
                leanOrder.BrokerId.Add(replacedByOrderId.ToString());
                OrderProvider.Add(leanOrder);
            }

            var replacedOrder = new TestOrder(orderId, 2m)
            {
                OrderClass = OrderClass.MultiLegOptions,
                ReplacedByOrderId = replacedByOrderId,
                Legs =
                [
                    new TestOrder(buyLegId, 2m, OrderSide.Buy, AssetClass.UsOption) { Symbol = "AAPL261218C00310000" },
                    new TestOrder(sellLegId, 2m, OrderSide.Sell, AssetClass.UsOption) { Symbol = "AAPL261218C00320000" }
                ]
            };

            var orderEvents = new List<OrderEvent>();
            void OnOrdersStatusChanged(object _, List<OrderEvent> oes)
            {
                orderEvents.AddRange(oes);
            }

            Brokerage.OrdersStatusChanged += OnOrdersStatusChanged;
            try
            {
                AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Replaced, Guid.NewGuid(), replacedOrder));
            }
            finally
            {
                Brokerage.OrdersStatusChanged -= OnOrdersStatusChanged;
            }

            Assert.That(orderEvents, Has.Count.EqualTo(2));
            Assert.That(orderEvents.Select(orderEvent => orderEvent.Status), Is.All.EqualTo(OrderStatus.UpdateSubmitted));

            AlpacaBrokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Canceled, Guid.NewGuid(), CreateBullCallSpreadOrder(replacedByOrderId, buyLegId, sellLegId, 2m)));
        }

        [Test]
        public void TryConvertToLeanOrdersSkipsANotionalOrderAndKeepsTheOthers()
        {
            // Alpaca reports an order submitted by notional value with no quantity, next to a usual order for 3 AAPL
            var notionalOrder = new TestOrder(Guid.NewGuid(), OrderSide: OrderSide.Buy, AssetClass: AssetClass.Crypto)
            {
                Symbol = "BTC/USD",
                Quantity = null,
                Notional = 500m,
                OrderType = OrderType.Market,
                SubmittedAtUtc = DateTime.UtcNow
            };
            var quantityOrderId = Guid.NewGuid();
            var quantityOrder = CreateLimitOrder(quantityOrderId, 0m);

            var messages = new List<BrokerageMessageEvent>();
            void OnMessage(object _, BrokerageMessageEvent message)
            {
                messages.Add(message);
            }

            Brokerage.Message += OnMessage;
            var leanOrders = new List<Order>();
            try
            {
                // twice, as two reads of the open orders would
                for (var i = 0; i < 2; i++)
                {
                    foreach (var brokerageOrder in new[] { notionalOrder, quantityOrder })
                    {
                        if (AlpacaBrokerage.TryConvertToLeanOrders(brokerageOrder, out var convertedOrders))
                        {
                            leanOrders.AddRange(convertedOrders);
                        }
                    }
                }
            }
            finally
            {
                Brokerage.Message -= OnMessage;
            }

            Assert.That(leanOrders, Has.Count.EqualTo(2));
            Assert.That(leanOrders.Select(leanOrder => leanOrder.BrokerId.Single()), Is.All.EqualTo(quantityOrderId.ToString()));
            Assert.That(leanOrders.Select(leanOrder => leanOrder.Quantity), Is.All.EqualTo(3m));
            // one warning, the connection may send messages of its own meanwhile
            var notionalOrderMessages = messages.Where(message => message.Message.Contains(notionalOrder.OrderId.ToString())).ToList();
            Assert.That(notionalOrderMessages, Has.Count.EqualTo(1));
            Assert.That(notionalOrderMessages[0].Type, Is.EqualTo(BrokerageMessageType.Warning));
        }

        /// <summary>
        /// A limit order for 3 AAPL as Alpaca reports it back, with the quantity it already filled.
        /// </summary>
        private static TestOrder CreateLimitOrder(Guid orderId, decimal filledQuantity, OrderSide orderSide = OrderSide.Buy)
        {
            return new TestOrder(orderId, filledQuantity, orderSide)
            {
                Quantity = 3m,
                OrderType = OrderType.Limit,
                LimitPrice = 1m,
                SubmittedAtUtc = DateTime.UtcNow
            };
        }

        /// <summary>
        /// The AAPL 310/320 bull call spread of the live combo tests as Alpaca reports it: 5 spreads, a limit of 9.1, each leg under its own id,
        /// the leg averages those of the live run unless given.
        /// </summary>
        private static TestOrder CreateBullCallSpreadOrder(Guid orderId, Guid buyLegId, Guid sellLegId, decimal filledQuantity, decimal buyLegAverageFillPrice = 40.35m, decimal sellLegAverageFillPrice = 31.25m)
        {
            var submittedAtUtc = DateTime.UtcNow;
            return new TestOrder(orderId, filledQuantity)
            {
                Symbol = string.Empty,
                Quantity = 5m,
                OrderClass = OrderClass.MultiLegOptions,
                OrderType = OrderType.Limit,
                LimitPrice = 9.1m,
                SubmittedAtUtc = submittedAtUtc,
                Legs =
                [
                    new TestOrder(buyLegId, filledQuantity, OrderSide.Buy, AssetClass.UsOption) { Symbol = "AAPL261218C00310000", Quantity = 5m, AverageFillPrice = buyLegAverageFillPrice, SubmittedAtUtc = submittedAtUtc },
                    new TestOrder(sellLegId, filledQuantity, OrderSide.Sell, AssetClass.UsOption) { Symbol = "AAPL261218C00320000", Quantity = 5m, AverageFillPrice = sellLegAverageFillPrice, SubmittedAtUtc = submittedAtUtc }
                ]
            };
        }
    }
}