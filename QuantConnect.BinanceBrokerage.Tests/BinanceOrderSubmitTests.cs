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
using System.Linq;
using Newtonsoft.Json;
using NUnit.Framework;
using QuantConnect.Util;
using QuantConnect.Orders;
using System.Collections.Generic;
using QuantConnect.Brokerages.Binance.Messages;

namespace QuantConnect.Brokerages.Binance.Tests
{
    [TestFixture]
    public class BinanceOrderSubmitTests
    {
        // the cross margin order endpoint sends some transact times in microseconds
        [TestCase(1797379200500797, 500797)]
        [TestCase(1797379200500, 500000)]
        public void SubmittedEventTimeIsTheTransactTime(long transactTime, int microseconds)
        {
            var symbol = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            using var client = new BinanceCrossMarginRestApiClient(new SymbolPropertiesDatabaseSymbolMapper(Market.Binance), null,
                "key", "secret", "https://api.binance.com", new RateGate(10, TimeSpan.FromSeconds(1)));
            var newOrder = JsonConvert.DeserializeObject<NewOrder>($@"{{""symbol"":""BTCUSDT"",""orderId"":28,""clientOrderId"":""a"",""transactTime"":{transactTime},
                ""price"":""90000"",""origQty"":""0.001"",""executedQty"":""0"",""status"":""NEW"",""timeInForce"":""GTC"",""type"":""LIMIT"",""side"":""BUY""}}");
            var orderEvents = new List<OrderEvent>();
            client.OrderStatusChanged += (_, orderEvent) => orderEvents.Add(orderEvent);

            client.OnOrderSubmit(newOrder, new LimitOrder(symbol, 0.001m, 90000, DateTime.UtcNow));

            var submitted = orderEvents.Single();
            Assert.AreEqual(OrderStatus.Submitted, submitted.Status);
            Assert.AreEqual(new DateTime(2026, 12, 16).AddTicks(microseconds * TimeSpan.TicksPerMicrosecond), submitted.UtcTime);
        }
    }
}
