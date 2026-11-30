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
using Moq;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using QuantConnect.Tests;
using QuantConnect.Orders;
using System.Collections.Generic;
using QuantConnect.Tests.Brokerages;
using QuantConnect.Brokerages.Alpaca.Tests.Models;
using AlpacaMarket = Alpaca.Markets;

namespace QuantConnect.Brokerages.Alpaca.Tests
{
    /// <summary>
    /// Hermetic tests of the contingent orders support through the bracket, oco and oto order classes
    /// </summary>
    [TestFixture]
    public class AlpacaBrokerageContingentOrdersTests
    {
        [TestCase(AlpacaMarket.OrderStatus.Held, true)]
        [TestCase(AlpacaMarket.OrderStatus.New, true)]
        [TestCase(AlpacaMarket.OrderStatus.Accepted, true)]
        [TestCase(AlpacaMarket.OrderStatus.PartiallyFilled, true)]
        [TestCase(AlpacaMarket.OrderStatus.Filled, false)]
        [TestCase(AlpacaMarket.OrderStatus.Canceled, false)]
        [TestCase(AlpacaMarket.OrderStatus.Expired, false)]
        [TestCase(AlpacaMarket.OrderStatus.Rejected, false)]
        public void HeldOrdersAreOpen(AlpacaMarket.OrderStatus status, bool expected)
        {
            Assert.AreEqual(expected, AlpacaBrokerage.IsOpen(status));
        }

        [Test]
        public void AdvancedOrdersKeepTheLeanOrderSettings()
        {
            var order = new LimitOrder(Symbols.SPY, 10, 100, new DateTime(2024, 1, 2), properties: new AlpacaOrderProperties { TimeInForce = TimeInForce.Day, OutsideRegularTradingHours = true });
            var request = AlpacaMarket.LimitOrder.Buy("SPY", AlpacaMarket.OrderQuantity.Fractional(10), 100).Bracket(110, 90).WithLeanOrderSettings(order);

            Assert.AreEqual(AlpacaMarket.TimeInForce.Day, request.Duration);
            Assert.IsTrue(request.ExtendedHours == true);
            Assert.AreEqual(AlpacaMarket.OrderClass.Bracket, ((AlpacaMarket.BracketOrder)request).OrderClass);
        }

        [TestCase(AlpacaMarket.TradeEvent.Canceled)]
        [TestCase(AlpacaMarket.TradeEvent.Expired)]
        public void HeldOcoLegClosedBeforeReleaseEmitsCanceledOnce(AlpacaMarket.TradeEvent terminalEvent)
        {
            // Alpaca holds the stop loss of an oco and sends no new event for it while it is held,
            // then cancels it with its sibling, or expires it at the close, and may replay that update
            using var placed = new PlacedOneCancelsOther();
            var held = placed.StopLossLeg;

            placed.Handle(
                new TestTradeUpdate(AlpacaMarket.TradeEvent.Held, null, held),
                new TestTradeUpdate(terminalEvent, null, held),
                new TestTradeUpdate(terminalEvent, null, held));

            Assert.That(placed.OrderEvents, Has.Count.EqualTo(1));
            Assert.That(placed.OrderEvents[0].OrderId, Is.EqualTo(placed.StopLoss.Id));
            Assert.That(placed.OrderEvents[0].Status, Is.EqualTo(OrderStatus.Canceled));
            Assert.That(placed.StopLoss.Status, Is.EqualTo(OrderStatus.Canceled));
            Assert.That(placed.Brokerage._duplicationExecutionOrderIdByBrokerageOrderId, Does.Not.ContainKey(held.OrderId));
        }

        [Test]
        public void HeldOcoLegReleasedAndFilledEmitsFilledOnce()
        {
            // the take profit is done, so Alpaca releases the stop loss with a new event, fills it and replays the fill
            using var placed = new PlacedOneCancelsOther();
            var held = placed.StopLossLeg;
            var fill = new TestTradeUpdate(AlpacaMarket.TradeEvent.Fill, Guid.NewGuid(), held with { FilledQuantity = 1, OrderSide = AlpacaMarket.OrderSide.Sell });

            placed.Handle(
                new TestTradeUpdate(AlpacaMarket.TradeEvent.Held, null, held),
                new TestTradeUpdate(AlpacaMarket.TradeEvent.New, null, held),
                fill,
                fill);

            Assert.That(placed.OrderEvents, Has.Count.EqualTo(1));
            Assert.That(placed.OrderEvents[0].OrderId, Is.EqualTo(placed.StopLoss.Id));
            Assert.That(placed.OrderEvents[0].Status, Is.EqualTo(OrderStatus.Filled));
            Assert.That(placed.OrderEvents[0].FillQuantity, Is.EqualTo(-1m));
            Assert.That(placed.Brokerage._duplicationExecutionOrderIdByBrokerageOrderId, Does.Not.ContainKey(held.OrderId));
        }

        [Test]
        public void ReplayedHeldUpdateDoesNotTrackReplacedOrderAgain()
        {
            // a held update replayed after the order was replaced must not make its retired id count its fills again
            using var placed = new PlacedOneCancelsOther(quantity: 2);
            var held = placed.StopLossLeg;
            var replacedById = Guid.NewGuid();
            var heldUpdate = new TestTradeUpdate(AlpacaMarket.TradeEvent.Held, null, held);
            var partialFill = new TestTradeUpdate(AlpacaMarket.TradeEvent.PartialFill, Guid.NewGuid(), held with { FilledQuantity = 1, OrderSide = AlpacaMarket.OrderSide.Sell });

            placed.Handle(
                heldUpdate,
                new TestTradeUpdate(AlpacaMarket.TradeEvent.New, null, held),
                partialFill,
                new TestTradeUpdate(AlpacaMarket.TradeEvent.Replaced, null, held with { FilledQuantity = 1, ReplacedByOrderId = replacedById }),
                heldUpdate);

            Assert.That(placed.OrderEvents.Select(orderEvent => orderEvent.Status), Is.EqualTo(new[] { OrderStatus.PartiallyFilled, OrderStatus.UpdateSubmitted }));
            Assert.That(placed.OrderEvents[0].FillQuantity, Is.EqualTo(-1m));
            Assert.That(placed.Brokerage._duplicationExecutionOrderIdByBrokerageOrderId, Does.Not.ContainKey(held.OrderId));
            Assert.That(placed.Brokerage._duplicationExecutionOrderIdByBrokerageOrderId, Does.ContainKey(replacedById));
        }

        /// <summary>
        /// An oco exit placed through a mocked Alpaca trading client: a take profit holding the stop loss as its leg
        /// </summary>
        private sealed class PlacedOneCancelsOther : IDisposable
        {
            private readonly OrderProvider _orderProvider = new();

            public AlpacaBrokerage Brokerage { get; }
            public LimitOrder TakeProfit { get; }
            public StopMarketOrder StopLoss { get; }
            public TestOrder StopLossLeg { get; }

            /// <summary>
            /// The order events after the oco was submitted
            /// </summary>
            public List<OrderEvent> OrderEvents { get; } = [];

            public PlacedOneCancelsOther(decimal quantity = 1)
            {
                StopLossLeg = new TestOrder(Guid.NewGuid())
                {
                    Quantity = quantity,
                    OrderType = AlpacaMarket.OrderType.Stop,
                    OrderClass = AlpacaMarket.OrderClass.OneCancelsOther,
                    OrderStatus = AlpacaMarket.OrderStatus.Held
                };
                var response = new TestOrder(Guid.NewGuid())
                {
                    Quantity = quantity,
                    OrderType = AlpacaMarket.OrderType.Limit,
                    OrderClass = AlpacaMarket.OrderClass.OneCancelsOther,
                    OrderStatus = AlpacaMarket.OrderStatus.New,
                    Legs = [StopLossLeg]
                };

                var tradingClient = new Mock<AlpacaMarket.IAlpacaTradingClient>();
                tradingClient.Setup(client => client.ListAssetsAsync(It.IsAny<AlpacaMarket.AssetsRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(Array.Empty<AlpacaMarket.IAsset>());
                tradingClient.Setup(client => client.PostOrderAsync(It.IsAny<AlpacaMarket.OrderBase>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(response);

                Brokerage = new AlpacaBrokerage(tradingClient.Object, _orderProvider, new SecurityProvider(new(), BrokerageName.Alpaca, _orderProvider));

                TakeProfit = new LimitOrder(Symbols.AAPL, -quantity, 200m, DateTime.UtcNow);
                StopLoss = new StopMarketOrder(Symbols.AAPL, -quantity, 100m, DateTime.UtcNow);
                _orderProvider.Add(TakeProfit);
                _orderProvider.Add(StopLoss);
                OrderContingency.Relate(ContingencyType.OneCancelsOther, [TakeProfit, StopLoss]);

                var submitted = new List<OrderEvent>();
                Brokerage.OrdersStatusChanged += (_, orderEvents) =>
                {
                    foreach (var orderEvent in orderEvents)
                    {
                        _orderProvider.HandleOrderEvent(orderEvent);
                    }
                    (submitted.Count < 2 ? submitted : OrderEvents).AddRange(orderEvents);
                };

                Assert.IsTrue(Brokerage.PlaceOrder(TakeProfit));
                Assert.IsTrue(Brokerage.PlaceOrder(StopLoss));
                Assert.That(submitted.Select(orderEvent => orderEvent.Status), Is.EqualTo(new[] { OrderStatus.Submitted, OrderStatus.Submitted }));
                Assert.That(StopLoss.BrokerId, Is.EqualTo(new[] { StopLossLeg.OrderId.ToString() }));
            }

            public void Handle(params TestTradeUpdate[] tradeUpdates)
            {
                foreach (var tradeUpdate in tradeUpdates)
                {
                    Brokerage.HandleTradeUpdate(tradeUpdate);
                }
            }

            public void Dispose()
            {
                Brokerage.Dispose();
            }
        }
    }
}
