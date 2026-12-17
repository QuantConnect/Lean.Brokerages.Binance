/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2026 QuantConnect Corporation.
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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using QuantConnect.Brokerages.Binance.Extensions;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Orders;
using QuantConnect.Packets;
using QuantConnect.Securities;
using QuantConnect.Securities.Crypto;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Util;

namespace QuantConnect.Brokerages.Binance.Tests
{
    [TestFixture]
    public class BinanceCrossMarginUserDataStreamTests
    {
        private const string TestApiKey = "test-api-key";
        private const string TestApiSecret = "test-api-secret";
        private const string SpotDataWsUrl = "wss://stream.binance.com:9443/ws";
        private const string SpotOrderWsUrl = "wss://ws-api.binance.com:9443/ws-api/v3";
        private const string CrossMarginPrivateWsUrl = "wss://fstream.binance.com/private/ws";
        private const string BinanceUSWsUrl = "wss://stream.binance.us:9443/ws";
        private const string FuturesWsUrl = "wss://fstream.binance.com/private/ws";
        private const string CoinFuturesWsUrl = "wss://dstream.binance.com/ws";

        [Test]
        public void CrossMarginListenKeyLifecycle_KeyA_Refresh_Close_KeyB_AndFillAfterReconnect()
        {
            var listenKeys = new Queue<string>(new[] { "keyA", "keyB" });
            using var putReceived = new ManualResetEventSlim(false);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    var nextKey = listenKeys.Dequeue();
                    return (200, $"{{\"listenKey\":\"{nextKey}\"}}");
                }
                if (req.Method == "PUT" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    putReceived.Set();
                    return (200, string.Empty);
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[{\"asset\":\"USDT\",\"free\":\"1000\",\"locked\":\"0\",\"borrowed\":\"0\",\"interest\":\"0\",\"netAsset\":\"1000\"}]}");
                }
                if (req.Method == "POST" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":50001,\"transactTime\":1700000000000}");
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance));
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var orderEvents = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
            brokerage.OrderIdChanged += (_, e) =>
            {
                var tracked = orderProcessor.GetOrderById(e.OrderId);
                if (tracked != null)
                {
                    foreach (var id in e.BrokerId)
                    {
                        if (!tracked.BrokerId.Contains(id))
                        {
                            tracked.BrokerId.Add(id);
                        }
                    }
                }
            };

            // 1. Startup -> POST v2 returns keyA -> private WS connects to wss://fstream.binance.com/private/ws/keyA
            var balances = brokerage.GetCashBalance();
            Assert.AreEqual(1, balances.Count);
            Assert.IsInstanceOf<BinanceCrossMarginRestApiClient>(brokerage.ExposedApiClient);
            Assert.AreEqual("keyA", brokerage.ExposedApiClient.SessionId);
            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual(new[] { $"{CrossMarginPrivateWsUrl}/keyA" }, fakeWs.ConnectedUrls);
            Assert.IsEmpty(fakeWs.SentMessages, "Margin v2 must not send any WebSocket subscribe frames.");
            Assert.AreEqual(30 * 60 * 1000, brokerage.KeepAliveTimer.Interval);
            Assert.IsTrue(brokerage.KeepAliveTimer.Enabled);
            Assert.AreEqual(23.5 * 60 * 60 * 1000, brokerage.ReconnectTimer.Interval);
            Assert.IsTrue(brokerage.ReconnectTimer.Enabled);

            var postA = server.Requests.Single(r => r.Method == "POST" && r.Path == "/sapi/v2/margin/listen-key");
            Assert.AreEqual(TestApiKey, postA.ApiKeyHeader);
            Assert.IsEmpty(postA.Query);
            Assert.IsEmpty(postA.Body);
            Assert.AreEqual(0, postA.ContentLength);

            // 2. Refresh -> PUT v2 with X-MBX-APIKEY only and empty body, extends keyA without reopening or sending WS frames
            brokerage.KeepAliveTimer.AutoReset = false;
            brokerage.KeepAliveTimer.Interval = 20;
            Assert.IsTrue(putReceived.Wait(TimeSpan.FromSeconds(5)), "Keep-alive timer did not send PUT request.");
            // Give the Elapsed handler a brief moment to complete after the server responded
            Thread.Sleep(50);

            var putReq = server.Requests.Single(r => r.Method == "PUT" && r.Path == "/sapi/v2/margin/listen-key");
            Assert.AreEqual(TestApiKey, putReq.ApiKeyHeader);
            Assert.IsEmpty(putReq.Query);
            Assert.IsEmpty(putReq.Body, "Margin v2 PUT must not send a listenKey form body.");
            Assert.AreEqual(0, putReq.ContentLength);
            Assert.AreEqual("keyA", brokerage.ExposedApiClient.SessionId);
            Assert.AreEqual(1, fakeWs.ConnectCount, "PUT keep-alive must not reopen the WebSocket.");
            Assert.IsEmpty(fakeWs.SentMessages, "PUT keep-alive must not send any WebSocket subscribe frames.");

            // 3. Close -> stop keep-alive and DELETE v2 with empty body, clears SessionId
            brokerage.KeepAliveTimer.Interval = 30 * 60 * 1000;
            brokerage.KeepAliveTimer.AutoReset = true;
            brokerage.Disconnect();

            Assert.IsFalse(brokerage.IsConnected);
            Assert.IsFalse(brokerage.KeepAliveTimer.Enabled);
            Assert.IsFalse(brokerage.ReconnectTimer.Enabled);
            Assert.IsNull(brokerage.ExposedApiClient.SessionId, "Successful DELETE must clear SessionId.");

            var deleteReq = server.Requests.Single(r => r.Method == "DELETE" && r.Path == "/sapi/v2/margin/listen-key");
            Assert.AreEqual(TestApiKey, deleteReq.ApiKeyHeader);
            Assert.IsEmpty(deleteReq.Query);
            Assert.IsEmpty(deleteReq.Body, "Margin v2 DELETE must not send a listenKey form body.");
            Assert.AreEqual(0, deleteReq.ContentLength);

            // 4. Reconnect -> POST v2 returns keyB -> private WS opens with keyB, no subscribe frames
            brokerage.Connect();

            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual("keyB", brokerage.ExposedApiClient.SessionId);
            Assert.IsTrue(brokerage.KeepAliveTimer.Enabled);
            Assert.IsTrue(brokerage.ReconnectTimer.Enabled);
            Assert.AreEqual(
                new[] { $"{CrossMarginPrivateWsUrl}/keyA", $"{CrossMarginPrivateWsUrl}/keyB" },
                fakeWs.ConnectedUrls);
            Assert.AreEqual(2, fakeWs.ConnectCount);
            Assert.IsEmpty(fakeWs.SentMessages, "Reconnect must not send any WebSocket subscribe frames.");

            var postRequests = server.Requests.Where(r => r.Method == "POST" && r.Path == "/sapi/v2/margin/listen-key").ToList();
            Assert.AreEqual(2, postRequests.Count);

            // 5. Place v1 margin REST order and receive fill on the reconnected stream (key B)
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var order = WithOrderId(new MarketOrder(btcUsdt, 0.5m, DateTime.UtcNow), 1);
            orderProcessor.AddOrder(order);
            Assert.IsTrue(brokerage.PlaceOrder(order));

            var orderPost = server.Requests.Single(r => r.Method == "POST" && r.Path == "/sapi/v1/margin/order");
            Assert.IsTrue(orderPost.Body.Contains("isisolated=FALSE", StringComparison.Ordinal));
            Assert.IsTrue(orderPost.Body.Contains("sideEffectType=MARGIN_BUY", StringComparison.Ordinal));

            // Simulate NEW then TRADE/FILLED on keyB stream
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "50001", "MARKET", "BUY", "NEW", "NEW", "0.5", "0", "0"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "50001", "MARKET", "BUY", "TRADE", "FILLED", "0.5", "0.5", "65000"));

            Assert.IsEmpty(
                server.Requests.Where(r => r.Method == "GET" && r.Path == "/sapi/v1/margin/order"),
                "Tracked orders must not trigger external order verification queries.");

            var fillEvent = orderEvents.Single(e => e.Status == OrderStatus.Filled);
            Assert.AreEqual(1, fillEvent.OrderId);
            Assert.AreEqual(0.5m, fillEvent.FillQuantity);
            Assert.AreEqual(65000m, fillEvent.FillPrice);
        }

        [TestCase("{\"token\":\"legacy-token-only\"}", TestName = "TokenFieldOnly_Throws")]
        [TestCase("{\"listenKey\":\"\"}", TestName = "EmptyListenKey_Throws")]
        [TestCase("{}", TestName = "MissingListenKey_Throws")]
        public void CreateListenKey_RequiresListenKeyField(string responseJson)
        {
            using var server = new LocalHttpServer(_ => (200, responseJson));
            using var rateGate = new RateGate(10, TimeSpan.FromSeconds(1));
            using var client = new BinanceCrossMarginRestApiClient(
                new SymbolPropertiesDatabaseSymbolMapper(Market.Binance), null, TestApiKey, TestApiSecret, server.BaseUrl, rateGate);

            Assert.Throws<Exception>(() => client.CreateListenKey());
            Assert.IsNull(client.SessionId);
        }

        [Test]
        public void StopSession_ClearsSessionIdOnlyOnHttp200()
        {
            var deleteStatuses = new Queue<int>(new[] { 500, 200 });
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"key1\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (deleteStatuses.Dequeue(), string.Empty);
                }
                return (404, string.Empty);
            });

            using var rateGate = new RateGate(10, TimeSpan.FromSeconds(1));
            using var client = new BinanceCrossMarginRestApiClient(
                new SymbolPropertiesDatabaseSymbolMapper(Market.Binance), null, TestApiKey, TestApiSecret, server.BaseUrl, rateGate);

            Assert.AreEqual("key1", client.CreateListenKey());

            // Non-200 DELETE preserves SessionId
            client.StopSession();
            Assert.AreEqual("key1", client.SessionId);

            // 200 empty body clears SessionId
            client.StopSession();
            Assert.IsNull(client.SessionId);

            // Subsequent StopSession is a no-op once SessionId is cleared
            client.StopSession();
            Assert.AreEqual(2, server.Requests.Count(r => r.Method == "DELETE"));
        }

        [Test]
        public void MixedExternalOrders_CrossNotified_IsolatedSkipped_TrackedNoLookup()
        {
            var verifiedSignedQueries = new ConcurrentQueue<RecordedRequest>();
            using var allQueriesDone = new CountdownEvent(4);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    verifiedSignedQueries.Enqueue(req);
                    AssertValidSignedCrossMarginOrderQuery(req, TestApiKey, TestApiSecret);

                    var orderId = req.QueryParams["orderId"];
                    var response = orderId switch
                    {
                        // External Cross Margin market order that already filled immediately
                        "2001" => (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":2001,\"status\":\"FILLED\",\"isIsolated\":false}"),
                        // Isolated order on a symbol that also supports Cross Margin -> -2013
                        "2002" => (400, "{\"code\":-2013,\"msg\":\"Order does not exist.\"}"),
                        // Isolated order on an isolated-only pair -> -3028
                        "2003" => (400, "{\"code\":-3028,\"msg\":\"Not a valid margin pair.\"}"),
                        // Defensive: HTTP 200 with isIsolated: true
                        "2004" => (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":2004,\"status\":\"NEW\",\"isIsolated\":true}"),
                        _ => (404, string.Empty)
                    };
                    allQueriesDone.Signal();
                    return response;
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var nextExternalOrderId = 100;
            var notifiedOrders = new ConcurrentQueue<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) =>
            {
                WithOrderId(e.Order, Interlocked.Increment(ref nextExternalOrderId) - 1);
                orderProcessor.AddOrder(e.Order);
                notifiedOrders.Enqueue(e.Order);
            };

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };

            // Connect user data stream
            brokerage.GetCashBalance();

            // Pre-register a Lean-tracked order
            var trackedOrder = WithOrderId(new LimitOrder(btcUsdt, 1m, 60000m, DateTime.UtcNow), 1);
            trackedOrder.BrokerId.Add("1001");
            orderProcessor.AddOrder(trackedOrder);

            // 1. Tracked order NEW -> skipped with zero REST lookup
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "1001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
            Assert.AreEqual(0, verifiedSignedQueries.Count, "Tracked orders must not trigger a REST lookup.");
            Assert.AreEqual(0, notifiedOrders.Count);

            // 2. External Cross Margin market order (already filled before lookup runs) -> notified + filled in order
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2001", "MARKET", "BUY", "NEW", "NEW", "0.25", "0", "0"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2001", "MARKET", "BUY", "TRADE", "FILLED", "0.25", "0.25", "64000"));

            Assert.IsTrue(
                WaitUntil(() => orderEvents.Any(e => e.OrderId == 100 && e.Status == OrderStatus.Filled), TimeSpan.FromSeconds(5)),
                "Verified external Cross Margin order did not emit its fill event.");

            var firstQuery = verifiedSignedQueries.First();
            Assert.AreEqual("BTCUSDT", firstQuery.QueryParams["symbol"]);
            Assert.AreEqual("2001", firstQuery.QueryParams["orderId"]);
            Assert.AreEqual("FALSE", firstQuery.QueryParams["isIsolated"]);
            Assert.AreEqual(1, notifiedOrders.Count);
            Assert.AreEqual("2001", notifiedOrders.Single().BrokerId.Single());
            var eventsFor2001 = orderEvents.Where(e => e.OrderId == 100).ToList();
            Assert.AreEqual(new[] { OrderStatus.Submitted, OrderStatus.Filled }, eventsFor2001.Select(e => e.Status).ToArray());
            Assert.AreEqual(0.25m, eventsFor2001[1].FillQuantity);

            // 3. Isolated order (-2013) + follow-up fill -> skipped silently, no notification, no warning
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2002", "MARKET", "BUY", "NEW", "NEW", "0.5", "0", "0"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2002", "MARKET", "BUY", "TRADE", "FILLED", "0.5", "0.5", "64000"));

            // 4. Isolated-only pair (-3028) -> skipped silently, no notification, no warning
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "2003", "LIMIT", "SELL", "NEW", "NEW", "1", "0", "3500"));

            // 5. Defensive isIsolated: true -> skipped silently, no notification, no warning
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2004", "LIMIT", "BUY", "NEW", "NEW", "0.1", "0", "60000"));

            Assert.IsTrue(allQueriesDone.Wait(TimeSpan.FromSeconds(5)), "Expected all 4 external order lookups to complete.");
            // Give the completion callbacks a brief moment to post back into the message handler
            Thread.Sleep(50);

            Assert.AreEqual(4, verifiedSignedQueries.Count);
            Assert.AreEqual(1, notifiedOrders.Count, "Only the cross-margin external order should be notified.");
            Assert.IsEmpty(warnings, "Confirmed isolated orders must be skipped without warnings.");
        }

        [Test]
        public void OrderIdCollisionAcrossSymbols_IsolatedOrderDoesNotMatchOrFillTrackedOrder_TrackedNoLookup()
        {
            var queriedOrders = new ConcurrentQueue<(string Symbol, string OrderId)>();
            using var ethLookupDone = new ManualResetEventSlim(false);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    var sym = req.QueryParams["symbol"];
                    var oid = req.QueryParams["orderId"];
                    queriedOrders.Enqueue((sym, oid));
                    if (sym == "ETHUSDT" && oid == "1001")
                    {
                        ethLookupDone.Set();
                        return (400, "{\"code\":-2013,\"msg\":\"Order does not exist.\"}");
                    }
                    if (sym == "ETHUSDT" && oid == "1002")
                    {
                        return (200, "{\"symbol\":\"ETHUSDT\",\"orderId\":1002,\"status\":\"NEW\",\"isIsolated\":false}");
                    }
                    return (404, string.Empty);
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var ethUsdt = Symbol.Create("ETHUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt, ethUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var nextExternalOrderId = 200;
            var notifiedOrders = new ConcurrentQueue<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) =>
            {
                WithOrderId(e.Order, Interlocked.Increment(ref nextExternalOrderId) - 1);
                orderProcessor.AddOrder(e.Order);
                notifiedOrders.Enqueue(e.Order);
            };

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };

            brokerage.GetCashBalance();

            // Track BTCUSDT orders 1001 and 1002
            var trackedBtc1 = WithOrderId(new LimitOrder(btcUsdt, 1m, 60000m, DateTime.UtcNow), 1);
            trackedBtc1.BrokerId.Add("1001");
            orderProcessor.AddOrder(trackedBtc1);

            var trackedBtc2 = WithOrderId(new LimitOrder(btcUsdt, 2m, 61000m, DateTime.UtcNow), 2);
            trackedBtc2.BrokerId.Add("1002");
            orderProcessor.AddOrder(trackedBtc2);

            // 1. Isolated ETHUSDT 1001 collides with tracked BTCUSDT 1001 -> must verify and NOT fill or cancel BTCUSDT order 1
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "1001", "MARKET", "BUY", "NEW", "NEW", "1", "0", "0"));
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "1001", "MARKET", "BUY", "TRADE", "FILLED", "1", "1", "3500"));

            Assert.IsTrue(ethLookupDone.Wait(TimeSpan.FromSeconds(5)), "Isolated ETHUSDT 1001 must trigger cross-margin verification.");
            Thread.Sleep(50);

            // Follow-up fill and cancel after verification finishes must also NOT match BTCUSDT order 1
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "1001", "MARKET", "BUY", "TRADE", "FILLED", "1", "1", "3500"));
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "1001", "LIMIT", "BUY", "CANCELED", "CANCELED", "1", "0", "3500"));

            Assert.IsEmpty(orderEvents.Where(e => e.OrderId == 1), "Isolated ETHUSDT 1001 must never post fills or cancels to BTCUSDT order 1.");
            Assert.IsEmpty(notifiedOrders);
            Assert.IsEmpty(warnings);

            // 2. Genuine tracked BTCUSDT 1001 NEW + TRADE/FILLED -> matches order 1 with ZERO REST lookup
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "1001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "1001", "LIMIT", "BUY", "TRADE", "FILLED", "1", "1", "60000"));

            var btcFill = orderEvents.Single(e => e.OrderId == 1 && e.Status == OrderStatus.Filled);
            Assert.AreEqual(btcUsdt, btcFill.Symbol);
            Assert.AreEqual(60000m, btcFill.FillPrice);
            Assert.IsFalse(queriedOrders.Any(q => q.Symbol == "BTCUSDT"), "Genuine tracked BTCUSDT orders must never trigger REST lookups.");

            // 3. External Cross Margin ETHUSDT 1002 collides in ID with tracked BTCUSDT 1002 -> both coexist cleanly
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "1002", "LIMIT", "BUY", "NEW", "NEW", "3", "0", "3400"));
            Assert.IsTrue(
                WaitUntil(() => notifiedOrders.Count == 1, TimeSpan.FromSeconds(5)),
                "External Cross Margin ETHUSDT 1002 should be verified and notified.");

            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "1002", "LIMIT", "BUY", "TRADE", "FILLED", "3", "3", "3400"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "1002", "LIMIT", "BUY", "CANCELED", "CANCELED", "2", "0", "61000"));

            var ethFill = orderEvents.Single(e => e.OrderId == 200 && e.Status == OrderStatus.Filled);
            Assert.AreEqual(ethUsdt, ethFill.Symbol);
            Assert.AreEqual(3400m, ethFill.FillPrice);

            var btcCancel = orderEvents.Single(e => e.OrderId == 2 && e.Status == OrderStatus.Canceled);
            Assert.AreEqual(btcUsdt, btcCancel.Symbol);
        }

        [Test]
        public void ExternalOrderDeliveredDuringSocketStartup_IsVerifiedBeforeLazyFactoryReturns()
        {
            var queriedOrders = new ConcurrentQueue<(string Symbol, string OrderId)>();
            using var isolatedLookupDone = new ManualResetEventSlim(false);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    var sym = req.QueryParams["symbol"];
                    var oid = req.QueryParams["orderId"];
                    queriedOrders.Enqueue((sym, oid));
                    if (oid == "6001")
                    {
                        isolatedLookupDone.Set();
                        return (400, "{\"code\":-2013,\"msg\":\"Order does not exist.\"}");
                    }
                    if (oid == "6002")
                    {
                        return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":6002,\"status\":\"FILLED\",\"isIsolated\":false}");
                    }
                    return (404, string.Empty);
                }
                return (404, string.Empty);
            });

            // Deliver both an isolated NEW and a Cross Margin NEW + immediate TRADE/FILLED right after Open, before Connect() returns
            var fakeWs = new FakeWebSocket(ws =>
            {
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6002", "MARKET", "BUY", "NEW", "NEW", "0.5", "0", "0"));
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6002", "MARKET", "BUY", "TRADE", "FILLED", "0.5", "0.5", "65000"));
            });

            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var nextExternalOrderId = 300;
            var notifiedOrders = new ConcurrentQueue<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) =>
            {
                WithOrderId(e.Order, Interlocked.Increment(ref nextExternalOrderId) - 1);
                orderProcessor.AddOrder(e.Order);
                notifiedOrders.Enqueue(e.Order);
            };

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };

            // Triggers _apiClientLazy -> Connect(sessionId) -> startup messages before lazy factory returns
            brokerage.GetCashBalance();

            Assert.IsTrue(isolatedLookupDone.Wait(TimeSpan.FromSeconds(5)), "Startup isolated order must trigger verification.");
            Assert.IsTrue(
                WaitUntil(() => orderEvents.Any(e => e.OrderId == 300 && e.Status == OrderStatus.Filled), TimeSpan.FromSeconds(5)),
                "Startup Cross Margin order must be verified, notified, and filled in order.");
            Thread.Sleep(50);

            Assert.AreEqual(2, queriedOrders.Count);
            Assert.IsTrue(queriedOrders.Any(q => q.Symbol == "BTCUSDT" && q.OrderId == "6001"));
            Assert.IsTrue(queriedOrders.Any(q => q.Symbol == "BTCUSDT" && q.OrderId == "6002"));
            Assert.AreEqual(1, notifiedOrders.Count, "Isolated startup order 6001 must not be notified.");
            Assert.AreEqual("6002", notifiedOrders.Single().BrokerId.Single());
            Assert.AreEqual(
                new[] { OrderStatus.Submitted, OrderStatus.Filled },
                orderEvents.Where(e => e.OrderId == 300).Select(e => e.Status).ToArray());
        }

        [Test]
        public void SlowExternalLookups_DoNotBlockUnrelatedOrders_AndPreservePendingOrderEventOrder()
        {
            using var slowLookupsEntered = new CountdownEvent(3);
            using var releaseSlowLookups = new ManualResetEventSlim(false);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "POST" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":50002,\"transactTime\":1700000000000}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":50002,\"status\":\"CANCELED\"}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    var oid = req.QueryParams["orderId"];
                    slowLookupsEntered.Signal();
                    releaseSlowLookups.Wait(TimeSpan.FromSeconds(10));
                    return oid == "8001"
                        ? (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":8001,\"status\":\"FILLED\",\"isIsolated\":false}")
                        : (400, "{\"code\":-2013,\"msg\":\"Order does not exist.\"}");
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var nextExternalOrderId = 400;
            var notifiedOrders = new ConcurrentQueue<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) =>
            {
                WithOrderId(e.Order, Interlocked.Increment(ref nextExternalOrderId) - 1);
                orderProcessor.AddOrder(e.Order);
                notifiedOrders.Enqueue(e.Order);
            };

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };
            brokerage.OrderIdChanged += (_, e) =>
            {
                var tracked = orderProcessor.GetOrderById(e.OrderId);
                if (tracked != null)
                {
                    foreach (var id in e.BrokerId)
                    {
                        if (!tracked.BrokerId.Contains(id))
                        {
                            tracked.BrokerId.Add(id);
                        }
                    }
                }
            };

            brokerage.GetCashBalance();

            var trackedOrder = WithOrderId(new LimitOrder(btcUsdt, 1m, 60000m, DateTime.UtcNow), 1);
            trackedOrder.BrokerId.Add("1001");
            orderProcessor.AddOrder(trackedOrder);

            try
            {
                // Send two slow isolated NEWs + one slow Cross Margin order with NEW -> PARTIALLY_FILLED -> FILLED
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "7001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "7002", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "8001", "MARKET", "BUY", "NEW", "NEW", "1", "0", "0"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "8001", "MARKET", "BUY", "TRADE", "PARTIALLY_FILLED", "1", "0.3", "64000"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "8001", "MARKET", "BUY", "TRADE", "FILLED", "1", "0.7", "64100"));

                // Wait until all 3 external lookups are actively in-flight on the server
                Assert.IsTrue(slowLookupsEntered.Wait(TimeSpan.FromSeconds(5)), "All 3 slow lookups should be running concurrently in-flight.");

                // While all 3 lookups remain blocked, unrelated tracked fill, PlaceOrder, and CancelOrder must complete immediately
                var sw = Stopwatch.StartNew();
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "1001", "LIMIT", "BUY", "TRADE", "FILLED", "1", "1", "60000"));

                var newTracked = WithOrderId(new LimitOrder(btcUsdt, 0.5m, 59000m, DateTime.UtcNow), 2);
                orderProcessor.AddOrder(newTracked);
                Assert.IsTrue(brokerage.PlaceOrder(newTracked));
                Assert.IsTrue(brokerage.CancelOrder(newTracked));
                sw.Stop();

                Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(1), "Slow external order lookups must not block tracked fills, PlaceOrder, or CancelOrder.");
                Assert.IsTrue(orderEvents.Any(e => e.OrderId == 1 && e.Status == OrderStatus.Filled));
                Assert.IsEmpty(notifiedOrders, "Pending order 8001 must not notify before verification completes.");

                // Release all slow lookups -> 8001 must replay Submitted -> PartiallyFilled -> Filled in exact order
                releaseSlowLookups.Set();

                Assert.IsTrue(
                    WaitUntil(() => orderEvents.Any(e => e.OrderId == 400 && e.Status == OrderStatus.Filled), TimeSpan.FromSeconds(5)),
                    "Pending Cross Margin order 8001 did not replay its buffered events after verification.");
                Thread.Sleep(50);

                Assert.AreEqual(1, notifiedOrders.Count, "Only Cross Margin order 8001 should be notified.");
                Assert.AreEqual("8001", notifiedOrders.Single().BrokerId.Single());
                Assert.IsEmpty(warnings, "Confirmed isolated orders must not emit warnings.");

                var eventsFor8001 = orderEvents.Where(e => e.OrderId == 400).ToList();
                Assert.AreEqual(
                    new[] { OrderStatus.Submitted, OrderStatus.PartiallyFilled, OrderStatus.Filled },
                    eventsFor8001.Select(e => e.Status).ToArray());
                Assert.AreEqual(0.3m, eventsFor8001[1].FillQuantity);
                Assert.AreEqual(64000m, eventsFor8001[1].FillPrice);
                Assert.AreEqual(0.7m, eventsFor8001[2].FillQuantity);
                Assert.AreEqual(64100m, eventsFor8001[2].FillPrice);
            }
            finally
            {
                releaseSlowLookups.Set();
            }
        }

        [Test]
        public void FailedExternalLookup_PreservesFillsAndCancelsForOrdersImportedByLean_WithoutAdmittingUnverifiedExternalOrders()
        {
            using var lookupsEntered = new CountdownEvent(4);
            using var releaseLookups = new ManualResetEventSlim(false);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/openOrders")
                {
                    // Startup open-orders snapshot imports 6002, 6003, and 6005 (NOT 6004)
                    return (200, "[" +
                        "{\"symbol\":\"BTCUSDT\",\"orderId\":6002,\"orderListId\":-1,\"price\":\"65000\",\"origQty\":\"0.5\",\"executedQty\":\"0\",\"status\":\"NEW\",\"type\":\"LIMIT\",\"side\":\"BUY\",\"time\":1700000000000}," +
                        "{\"symbol\":\"BTCUSDT\",\"orderId\":6003,\"orderListId\":-1,\"price\":\"64500\",\"origQty\":\"1.0\",\"executedQty\":\"0\",\"status\":\"NEW\",\"type\":\"LIMIT\",\"side\":\"BUY\",\"time\":1700000000000}," +
                        "{\"symbol\":\"BTCUSDT\",\"orderId\":6005,\"orderListId\":-1,\"price\":\"64000\",\"origQty\":\"1.0\",\"executedQty\":\"0\",\"status\":\"NEW\",\"type\":\"LIMIT\",\"side\":\"BUY\",\"time\":1700000000000}" +
                        "]");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    lookupsEntered.Signal();
                    releaseLookups.Wait(TimeSpan.FromSeconds(10));
                    return (500, "{\"msg\":\"internal error\"}");
                }
                return (404, string.Empty);
            });

            // Deliver NEW events during socket open before GetOpenOrders() imports open orders into Lean:
            // - 6002: imported by GetOpenOrders(), then filled while lookup is pending and later returns HTTP 500
            // - 6003: imported by GetOpenOrders(), lookup fails with HTTP 500 first, then live partial fill arrives afterwards
            // - 6004: never imported by Lean, fill arrives while lookup is pending, then lookup fails with HTTP 500 -> must NOT be admitted or filled
            // - 6005: imported by GetOpenOrders(), then canceled while lookup is pending and later returns HTTP 500
            var fakeWs = new FakeWebSocket(ws =>
            {
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6002", "LIMIT", "BUY", "NEW", "NEW", "0.5", "0", "65000"));
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6003", "LIMIT", "BUY", "NEW", "NEW", "1.0", "0", "64500"));
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6004", "LIMIT", "BUY", "NEW", "NEW", "0.5", "0", "66000"));
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6005", "LIMIT", "BUY", "NEW", "NEW", "1.0", "0", "64000"));
            });

            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var notifiedOrders = new ConcurrentQueue<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) => notifiedOrders.Enqueue(e.Order);

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };

            try
            {
                // Startup Step 1: LoadCashBalance opens the socket and queues all 4 lookups (held on server)
                brokerage.GetCashBalance();
                Assert.IsTrue(lookupsEntered.Wait(TimeSpan.FromSeconds(5)), "All 4 startup lookups should be in-flight.");

                // Fill for untracked 6004 arrives while its lookup is pending
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6004", "LIMIT", "BUY", "TRADE", "FILLED", "0.5", "0.5", "66000"));

                // Startup Step 2: BrokerageSetupHandler imports open orders from GetOpenOrders() into Lean
                var importedOpenOrders = brokerage.GetOpenOrders();
                Assert.AreEqual(3, importedOpenOrders.Count);
                var nextOrderId = 1;
                foreach (var openOrder in importedOpenOrders)
                {
                    WithOrderId(openOrder, nextOrderId++);
                    orderProcessor.AddOrder(openOrder);
                }

                var imported6002 = importedOpenOrders.Single(o => o.BrokerId.Contains("6002"));
                var imported6003 = importedOpenOrders.Single(o => o.BrokerId.Contains("6003"));
                var imported6005 = importedOpenOrders.Single(o => o.BrokerId.Contains("6005"));
                Assert.AreSame(imported6002, brokerage.GetLeanOrder("6002", "BTCUSDT"));
                Assert.AreSame(imported6003, brokerage.GetLeanOrder("6003", "BTCUSDT"));
                Assert.AreSame(imported6005, brokerage.GetLeanOrder("6005", "BTCUSDT"));
                Assert.IsNull(brokerage.GetLeanOrder("6004", "BTCUSDT"));

                // Deliver live fill for 6002 and cancel for 6005 while lookups are still held
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6002", "LIMIT", "BUY", "TRADE", "FILLED", "0.5", "0.5", "65000"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6005", "LIMIT", "BUY", "CANCELED", "CANCELED", "1.0", "0", "64000"));

                // Release all 4 lookups -> every lookup fails with HTTP 500
                releaseLookups.Set();

                Assert.IsTrue(
                    WaitUntil(() =>
                        warnings.Count == 4 &&
                        orderEvents.Any(e => e.OrderId == imported6002.Id && e.Status == OrderStatus.Filled) &&
                        orderEvents.Any(e => e.OrderId == imported6005.Id && e.Status == OrderStatus.Canceled),
                        TimeSpan.FromSeconds(5)),
                    "Fills and cancellations for orders imported by Lean must survive a failed external lookup.");
                Thread.Sleep(50);

                // Live fill for imported 6003 arriving AFTER its lookup failed must still process normally
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6003", "LIMIT", "BUY", "TRADE", "PARTIALLY_FILLED", "1.0", "0.25", "64500"));

                Assert.IsEmpty(notifiedOrders, "Failed lookups must never admit unverified external orders or duplicate imported ones.");

                var fill6002 = orderEvents.Single(e => e.OrderId == imported6002.Id);
                Assert.AreEqual(OrderStatus.Filled, fill6002.Status);
                Assert.AreEqual(0.5m, fill6002.FillQuantity);
                Assert.AreEqual(65000m, fill6002.FillPrice);

                var partial6003 = orderEvents.Single(e => e.OrderId == imported6003.Id);
                Assert.AreEqual(OrderStatus.PartiallyFilled, partial6003.Status);
                Assert.AreEqual(0.25m, partial6003.FillQuantity);
                Assert.AreEqual(64500m, partial6003.FillPrice);

                var cancel6005 = orderEvents.Single(e => e.OrderId == imported6005.Id);
                Assert.AreEqual(OrderStatus.Canceled, cancel6005.Status);

                Assert.AreEqual(3, orderEvents.Count, "Untracked order 6004 must not emit any order events.");
            }
            finally
            {
                releaseLookups.Set();
            }
        }

        [TestCase(200, true, false, TestName = "PreBalancePartialFill_OnSocketOpen_Http200ReleasedFirst_DoesNotDoubleBookCash")]
        [TestCase(500, true, false, TestName = "PreBalancePartialFill_OnSocketOpen_Http500ReleasedFirst_DoesNotDoubleBookCash")]
        [TestCase(500, false, false, TestName = "PreBalancePartialFill_OnSocketOpen_LiveEventsWhileLookupPending_DoesNotDoubleBookCash")]
        [TestCase(200, true, true, TestName = "PreBalancePartialFill_DelayedBeforeOpenOrders_Http200ReleasedFirst_DoesNotDoubleBookCash")]
        [TestCase(500, true, true, TestName = "PreBalancePartialFill_DelayedBeforeOpenOrders_Http500ReleasedFirst_DoesNotDoubleBookCash")]
        [TestCase(200, false, true, TestName = "PreBalancePartialFill_DelayedBeforeOpenOrders_LiveEventsWhileLookupPending_DoesNotDoubleBookCash")]
        public void StartupPreBalancePartialFill_IsNotReplayedOntoCashSnapshot_WhileLiveFillsAndCancelsArePreserved(
            int lookupStatusCode, bool releaseLookupBeforeLiveEvents, bool delayPartialFillUntilBeforeOpenOrders)
        {
            using var lookupsEntered = new CountdownEvent(3);
            using var release6003 = new ManualResetEventSlim(false);
            using var release6002And6005 = new ManualResetEventSlim(false);
            var completedLookups = 0;

            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    // Nonempty startup cash balance already reflects 6003's initial partial buy (0.25 BTC @ 64500 USDT)
                    return (200, "{\"userAssets\":[" +
                        "{\"asset\":\"BTC\",\"free\":\"0.25\",\"locked\":\"0\",\"borrowed\":\"0\",\"interest\":\"0\",\"netAsset\":\"0.25\"}," +
                        "{\"asset\":\"USDT\",\"free\":\"83875\",\"locked\":\"0\",\"borrowed\":\"0\",\"interest\":\"0\",\"netAsset\":\"83875\"}" +
                        "]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/openOrders")
                {
                    // Matching open-orders snapshot: 6003 is PARTIALLY_FILLED with executedQty=0.25; 6002 & 6005 are NEW
                    return (200, "[" +
                        "{\"symbol\":\"BTCUSDT\",\"orderId\":6003,\"orderListId\":-1,\"price\":\"64500\",\"origQty\":\"1.0\",\"executedQty\":\"0.25\",\"status\":\"PARTIALLY_FILLED\",\"type\":\"LIMIT\",\"side\":\"BUY\",\"time\":1700000000000}," +
                        "{\"symbol\":\"BTCUSDT\",\"orderId\":6002,\"orderListId\":-1,\"price\":\"65000\",\"origQty\":\"0.5\",\"executedQty\":\"0\",\"status\":\"NEW\",\"type\":\"LIMIT\",\"side\":\"BUY\",\"time\":1700000000000}," +
                        "{\"symbol\":\"BTCUSDT\",\"orderId\":6005,\"orderListId\":-1,\"price\":\"64000\",\"origQty\":\"1.0\",\"executedQty\":\"0\",\"status\":\"NEW\",\"type\":\"LIMIT\",\"side\":\"BUY\",\"time\":1700000000000}" +
                        "]");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    var oid = req.QueryParams["orderId"];
                    lookupsEntered.Signal();
                    if (oid == "6003")
                    {
                        release6003.Wait(TimeSpan.FromSeconds(10));
                    }
                    else
                    {
                        release6002And6005.Wait(TimeSpan.FromSeconds(10));
                    }

                    Interlocked.Increment(ref completedLookups);
                    return lookupStatusCode == 200
                        ? (200, $"{{\"symbol\":\"BTCUSDT\",\"orderId\":{oid},\"status\":\"PARTIALLY_FILLED\",\"isIsolated\":false}}")
                        : (500, "{\"msg\":\"internal error\"}");
                }
                return (404, string.Empty);
            });

            var initialPartialFillReport = BuildExecutionReport("BTCUSDT", "6003", "LIMIT", "BUY", "TRADE", "PARTIALLY_FILLED", "1.0", "0.25", "64500");

            // Deliver early NEW events on socket open (and 6003's initial partial fill either here or delayed just before GetOpenOrders)
            var fakeWs = new FakeWebSocket(ws =>
            {
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6003", "LIMIT", "BUY", "NEW", "NEW", "1.0", "0", "64500"));
                if (!delayPartialFillUntilBeforeOpenOrders)
                {
                    ws.SimulateMessage(initialPartialFillReport);
                }
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6002", "LIMIT", "BUY", "NEW", "NEW", "0.5", "0", "65000"));
                ws.SimulateMessage(BuildExecutionReport("BTCUSDT", "6005", "LIMIT", "BUY", "NEW", "NEW", "1.0", "0", "64000"));
            });

            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor, portfolio) = CreateMockAlgorithmWithCryptoPortfolio(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var nextExternalOrderId = 500;
            var notifiedOrders = new ConcurrentQueue<Order>();
            var orderEvents = new ConcurrentQueue<OrderEvent>();

            try
            {
                // Startup Step 1: LoadCashBalance (BrokerageSetupHandler.cs:314,389) — opens WS, loads 0.25 BTC and 83875 USDT
                var balances = brokerage.GetCashBalance();
                foreach (var cash in balances)
                {
                    portfolio.SetCash(cash.Currency, cash.Amount, 0);
                }
                Assert.AreEqual(0.25m, portfolio.CashBook["BTC"].Amount);
                Assert.AreEqual(83875m, portfolio.CashBook["USDT"].Amount);
                Assert.IsTrue(lookupsEntered.Wait(TimeSpan.FromSeconds(5)), "All 3 startup lookups should be in-flight.");

                if (delayPartialFillUntilBeforeOpenOrders)
                {
                    // Delayed WebSocket report for the fill already in startup cash arrives after GetCashBalance() and before GetOpenOrders()
                    fakeWs.SimulateMessage(initialPartialFillReport);
                }

                // Startup Step 2: LoadExistingHoldingsAndOrders (BrokerageSetupHandler.cs:319,492-516)
                var importedOpenOrders = brokerage.GetOpenOrders();
                Assert.AreEqual(3, importedOpenOrders.Count);
                var nextOrderId = 1;
                foreach (var openOrder in importedOpenOrders)
                {
                    WithOrderId(openOrder, nextOrderId++);
                    orderProcessor.AddOrder(openOrder);
                }

                var imported6003 = importedOpenOrders.Single(o => o.BrokerId.Contains("6003"));
                var imported6002 = importedOpenOrders.Single(o => o.BrokerId.Contains("6002"));
                var imported6005 = importedOpenOrders.Single(o => o.BrokerId.Contains("6005"));
                Assert.AreEqual(OrderStatus.PartiallyFilled, imported6003.Status);

                // Startup Step 3: Transactions.Initialize (Engine.cs:342) attaches order handlers to SecurityPortfolioManager.ProcessFills
                brokerage.NewBrokerageOrderNotification += (_, e) =>
                {
                    WithOrderId(e.Order, Interlocked.Increment(ref nextExternalOrderId) - 1);
                    orderProcessor.AddOrder(e.Order);
                    notifiedOrders.Enqueue(e.Order);
                };
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    var fills = new List<OrderEvent>();
                    foreach (var orderEvent in events)
                    {
                        orderEvents.Enqueue(orderEvent);
                        if (orderEvent.Status == OrderStatus.Filled || orderEvent.Status == OrderStatus.PartiallyFilled)
                        {
                            fills.Add(orderEvent);
                        }
                    }
                    if (fills.Count > 0)
                    {
                        portfolio.ProcessFills(fills);
                    }
                };

                if (releaseLookupBeforeLiveEvents)
                {
                    // Release 6003 lookup BEFORE any live event arrives: pre-import partial fill must NOT replay
                    release6003.Set();
                    Assert.IsTrue(WaitUntil(() => Volatile.Read(ref completedLookups) >= 1, TimeSpan.FromSeconds(5)));
                    Thread.Sleep(50);

                    Assert.AreEqual(0.25m, portfolio.CashBook["BTC"].Amount, "Pre-import partial fill must not double-book BTC.");
                    Assert.AreEqual(83875m, portfolio.CashBook["USDT"].Amount, "Pre-import partial fill must not double-deduct USDT.");
                    Assert.IsEmpty(orderEvents, "No order events should be emitted for pre-import fills already in startup cash.");
                    Assert.IsEmpty(notifiedOrders, "Already-imported orders must not emit duplicate notifications.");
                }

                // Deliver subsequent LIVE fills and cancellations AFTER startup (while remaining lookups are still held)
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6003", "LIMIT", "BUY", "TRADE", "PARTIALLY_FILLED", "1.0", "0.25", "64500"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6003", "LIMIT", "BUY", "CANCELED", "CANCELED", "1.0", "0", "64500"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6002", "LIMIT", "BUY", "TRADE", "FILLED", "0.5", "0.5", "65000"));
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "6005", "LIMIT", "BUY", "CANCELED", "CANCELED", "1.0", "0", "64000"));

                // Release all remaining lookups
                release6003.Set();
                release6002And6005.Set();
                Assert.IsTrue(WaitUntil(() => Volatile.Read(ref completedLookups) == 3, TimeSpan.FromSeconds(5)));
                Thread.Sleep(50);

                // Portfolio must reflect startup cash (0.25 BTC, 83875 USDT) + ONLY the two live fills (0.25 @ 64500 + 0.50 @ 65000)
                Assert.AreEqual(1.00m, portfolio.CashBook["BTC"].Amount);
                Assert.AreEqual(35250m, portfolio.CashBook["USDT"].Amount);
                Assert.IsEmpty(notifiedOrders);

                var events6003 = orderEvents.Where(e => e.OrderId == imported6003.Id).ToList();
                Assert.AreEqual(new[] { OrderStatus.PartiallyFilled, OrderStatus.Canceled }, events6003.Select(e => e.Status).ToArray());
                Assert.AreEqual(0.25m, events6003[0].FillQuantity);

                var events6002 = orderEvents.Where(e => e.OrderId == imported6002.Id).ToList();
                Assert.AreEqual(new[] { OrderStatus.Filled }, events6002.Select(e => e.Status).ToArray());
                Assert.AreEqual(0.5m, events6002[0].FillQuantity);

                var events6005 = orderEvents.Where(e => e.OrderId == imported6005.Id).ToList();
                Assert.AreEqual(new[] { OrderStatus.Canceled }, events6005.Select(e => e.Status).ToArray());

                Assert.AreEqual(4, orderEvents.Count, "Pre-import partial fill must not emit an extra order event.");
            }
            finally
            {
                release6003.Set();
                release6002And6005.Set();
            }
        }

        [Test]
        public void IsolatedOrderBurst_PreservesTradingRateLimitCapacity_AndStaysWithinOverallWindow()
        {
            var lookupCount = 0;
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "POST" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":50010,\"transactTime\":1700000000000}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":1001,\"status\":\"CANCELED\"}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    Interlocked.Increment(ref lookupCount);
                    return (400, "{\"code\":-2013,\"msg\":\"Order does not exist.\"}");
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var ethUsdt = Symbol.Create("ETHUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt, ethUsdt);
            // Default LiveNodePacket uses DeploymentTarget.CloudPlatform (33 REST permits per 10 seconds)
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var notifiedOrders = new ConcurrentQueue<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) => notifiedOrders.Enqueue(e.Order);

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };

            // Consumes 2 of the 33 permits (POST listen-key + GET account), leaving 31 permits in the 10-second window
            brokerage.GetCashBalance();

            var trackedOrder = WithOrderId(new LimitOrder(btcUsdt, 1m, 60000m, DateTime.UtcNow), 1);
            trackedOrder.BrokerId.Add("1001");
            orderProcessor.AddOrder(trackedOrder);

            // Burst 40 distinct isolated ETHUSDT NEW reports (> the remaining 31 permits and > the full 33-permit window)
            const int burstSize = 40;
            for (var i = 0; i < burstSize; i++)
            {
                fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", (9000 + i).ToString(), "LIMIT", "BUY", "NEW", "NEW", "1", "0", "3500"));
            }

            // All 40 background verifications should settle quickly: capped at 8 REST lookups + 32 fast budget rejections
            Assert.IsTrue(
                WaitUntil(() => Volatile.Read(ref lookupCount) + warnings.Count == burstSize, TimeSpan.FromSeconds(3)),
                $"Expected all {burstSize} burst verifications to settle promptly (lookups={Volatile.Read(ref lookupCount)}, warnings={warnings.Count}).");
            Thread.Sleep(50);

            Assert.AreEqual(8, Volatile.Read(ref lookupCount),
                "Background verification must be capped at 25% (8 of 33) of the CloudPlatform window.");
            Assert.AreEqual(burstSize - 8, warnings.Count,
                "Excess unverified external orders beyond the verification budget must fail closed with a warning.");
            Assert.IsEmpty(notifiedOrders);

            // CancelOrder and PlaceOrder must run immediately using reserved trading permits (no 10s rate-limit stall)
            var sw = Stopwatch.StartNew();
            Assert.IsTrue(brokerage.CancelOrder(trackedOrder));
            var secondOrder = WithOrderId(new LimitOrder(btcUsdt, 0.5m, 59000m, DateTime.UtcNow), 2);
            orderProcessor.AddOrder(secondOrder);
            Assert.IsTrue(brokerage.PlaceOrder(secondOrder));
            sw.Stop();

            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(1),
                $"Trading requests must not stall on the rate limiter after an isolated order burst (took {sw.Elapsed.TotalMilliseconds:0}ms).");
            Assert.IsTrue(orderEvents.Any(e => e.OrderId == 1 && e.Status == OrderStatus.Canceled));
            Assert.LessOrEqual(server.Requests.Count, 33, "Total REST requests must stay within the existing 33-permit window.");
        }

        [Test]
        public void PreSessionHistoryRequests_ShareRateLimitBudgetWithExternalOrderVerification_PreservingTradingCapacity()
        {
            var lookupCount = 0;
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "GET" && req.Path == "/api/v3/klines")
                {
                    return (200, "[]");
                }
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/openOrders")
                {
                    return (200, "[]");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":1001,\"status\":\"CANCELED\"}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    Interlocked.Increment(ref lookupCount);
                    return (400, "{\"code\":-2013,\"msg\":\"Order does not exist.\"}");
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var ethUsdt = Symbol.Create("ETHUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt, ethUsdt);
            // Default LiveNodePacket uses DeploymentTarget.CloudPlatform (33 REST permits per 10 seconds)
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var orderEvents = new ConcurrentQueue<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    orderEvents.Enqueue(orderEvent);
                }
            };

            // Enumerate 22 one-hour minute-history requests BEFORE GetCashBalance()/GetOpenOrders()
            // (each uses a separate pre-session REST client created by GetHistoryImpl sharing _webApiRateLimiter)
            var historyEnd = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
            var exchangeHours = SecurityExchangeHours.AlwaysOpen(TimeZones.Utc);
            for (var i = 0; i < 22; i++)
            {
                var historyRequest = new Data.HistoryRequest(
                    historyEnd.AddHours(-1 - i),
                    historyEnd.AddHours(-i),
                    typeof(TradeBar),
                    btcUsdt,
                    Resolution.Minute,
                    exchangeHours,
                    TimeZones.Utc,
                    Resolution.Minute,
                    false,
                    false,
                    DataNormalizationMode.Raw,
                    TickType.Trade);
                _ = brokerage.GetHistory(historyRequest).ToList();
            }

            Assert.AreEqual(22, server.Requests.Count(r => r.Method == "GET" && r.Path == "/api/v3/klines"));
            Assert.IsEmpty(server.Requests.Where(r => r.Path == "/sapi/v2/margin/listen-key"),
                "Pre-session history requests must run on separate clients before the margin session opens.");

            // Startup balance + open orders bring shared gate consumption to 25 of 33 permits (leaving 8 permits < 16 reserve)
            brokerage.GetCashBalance();
            brokerage.GetOpenOrders();
            Assert.AreEqual(25, server.Requests.Count);

            var trackedOrder = WithOrderId(new LimitOrder(btcUsdt, 1m, 60000m, DateTime.UtcNow), 1);
            trackedOrder.BrokerId.Add("1001");
            orderProcessor.AddOrder(trackedOrder);

            // Send 8 distinct isolated ETHUSDT NEW reports — must NOT consume the remaining 8 trading permits
            const int isolatedBurst = 8;
            for (var i = 0; i < isolatedBurst; i++)
            {
                fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", (9500 + i).ToString(), "LIMIT", "BUY", "NEW", "NEW", "1", "0", "3500"));
            }

            Assert.IsTrue(
                WaitUntil(() => warnings.Count == isolatedBurst, TimeSpan.FromSeconds(3)),
                $"Expected all {isolatedBurst} verifications to fail fast inside reserved trading headroom (warnings={warnings.Count}, lookups={Volatile.Read(ref lookupCount)}).");
            Thread.Sleep(50);

            Assert.AreEqual(0, Volatile.Read(ref lookupCount),
                "External order verification must account for pre-session history requests sharing the same RateGate and spend 0 reserved permits.");

            // Canceling the tracked BTCUSDT order must proceed immediately using the preserved permits (not ~10s later)
            var sw = Stopwatch.StartNew();
            Assert.IsTrue(brokerage.CancelOrder(trackedOrder));
            sw.Stop();

            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(1),
                $"CancelOrder must not stall after pre-session history + isolated NEW burst (took {sw.Elapsed.TotalMilliseconds:0}ms).");
            Assert.IsTrue(orderEvents.Any(e => e.OrderId == 1 && e.Status == OrderStatus.Canceled));
            Assert.AreEqual(26, server.Requests.Count);
        }

        [TestCase(500, "{\"msg\":\"internal error\"}", TestName = "Server500_WarnsAndSkips")]
        [TestCase(429, "{\"code\":-1003,\"msg\":\"Too many requests\"}", TestName = "RateLimit429_WarnsAndSkipsWithoutRetry")]
        [TestCase(400, "{\"code\":-1021,\"msg\":\"Timestamp outside recvWindow\"}", TestName = "BadRequestOtherCode_WarnsAndSkips")]
        [TestCase(200, "not-json", TestName = "MalformedJson_WarnsAndSkips")]
        [TestCase(200, "{\"symbol\":\"ETHUSDT\",\"orderId\":9999,\"isIsolated\":false}", TestName = "MismatchedOrderPayload_WarnsAndSkips")]
        public void UnverifiableExternalMarginOrder_WarnsAndSkips(int statusCode, string responseBody)
        {
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    return (statusCode, responseBody);
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var notificationFired = false;
            brokerage.NewBrokerageOrderNotification += (_, _) => notificationFired = true;

            brokerage.GetCashBalance();

            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "3001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));

            Assert.IsTrue(WaitUntil(() => warnings.Count == 1, TimeSpan.FromSeconds(5)),
                "Unverifiable external orders must emit a warning.");
            Thread.Sleep(50);

            Assert.IsFalse(notificationFired, "Unverifiable external orders must not be notified.");
            Assert.AreEqual(1, warnings.Count, "Unverifiable external orders must emit a warning.");
            Assert.AreEqual(1, server.Requests.Count(r => r.Method == "GET" && r.Path == "/sapi/v1/margin/order"),
                "External order lookup must be single-attempt (no 429 retry sleeps).");
        }

        [Test]
        public void UnverifiableExternalMarginOrder_TimeoutIsBounded_WarnsAndSkips()
        {
            using var releaseServer = new ManualResetEventSlim(false);
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    // Stall far longer than the lookup timeout to prove bounding
                    releaseServer.Wait(TimeSpan.FromSeconds(10));
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":4001,\"isIsolated\":false}");
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var notificationFired = false;
            brokerage.NewBrokerageOrderNotification += (_, _) => notificationFired = true;

            brokerage.GetCashBalance();
            ((BinanceCrossMarginRestApiClient)brokerage.ExposedApiClient).ExternalOrderLookupTimeout = TimeSpan.FromMilliseconds(250);

            var sw = Stopwatch.StartNew();
            try
            {
                fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "4001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
                Assert.IsTrue(WaitUntil(() => warnings.Count == 1, TimeSpan.FromSeconds(3)), "Timed-out lookup must emit a warning.");
            }
            finally
            {
                releaseServer.Set();
            }
            sw.Stop();

            Assert.IsFalse(notificationFired);
            Assert.AreEqual(1, warnings.Count);
            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(2), "External order lookup must be bounded by its overall deadline.");
        }

        [Test]
        public async Task UnverifiableExternalMarginOrder_SlowTrickleResponseEnforcesTotalDeadline_WarnsAndSkips()
        {
            var payload = Encoding.UTF8.GetBytes("{\"symbol\":\"BTCUSDT\",\"orderId\":4003,\"status\":\"NEW\",\"isIsolated\":false}");
            using var server = new LocalHttpServer((context, req, ct) =>
            {
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = payload.Length;

                // Flush 1 byte every 100ms for 10 bytes (1.0s total) before sending the rest
                for (var i = 0; i < 10 && !ct.IsCancellationRequested; i++)
                {
                    context.Response.OutputStream.Write(payload, i, 1);
                    context.Response.OutputStream.Flush();
                    ct.WaitHandle.WaitOne(100);
                }

                if (!ct.IsCancellationRequested)
                {
                    context.Response.OutputStream.Write(payload, 10, payload.Length - 10);
                    context.Response.OutputStream.Flush();
                }
                context.Response.Close();
            });

            using var rateGate = new RateGate(10, TimeSpan.FromSeconds(1));
            using var client = new BinanceCrossMarginRestApiClient(
                new SymbolPropertiesDatabaseSymbolMapper(Market.Binance), null, TestApiKey, TestApiSecret, server.BaseUrl, rateGate)
            {
                ExternalOrderLookupTimeout = TimeSpan.FromMilliseconds(250)
            };

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            client.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var sw = Stopwatch.StartNew();
            var result = await client.IsOrderInAccountScopeAsync("BTCUSDT", "4003");
            sw.Stop();

            Assert.IsFalse(result, "Slow-trickling response exceeding the 250ms total deadline must fail closed.");
            Assert.AreEqual(1, warnings.Count);
            Assert.Less(sw.Elapsed, TimeSpan.FromMilliseconds(750), "Total lookup deadline must bound reading through the final response byte.");
        }

        [Test]
        public async Task UnverifiableExternalMarginOrder_ExhaustedRateLimiterIsBounded_WarnsAndSkips()
        {
            using var server = new LocalHttpServer(_ => (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":4002,\"isIsolated\":false}"));
            // Exhaust the single permit for 10 seconds
            using var rateGate = new RateGate(1, TimeSpan.FromSeconds(10));
            Assert.IsTrue(rateGate.WaitToProceed(TimeSpan.Zero));

            using var client = new BinanceCrossMarginRestApiClient(
                new SymbolPropertiesDatabaseSymbolMapper(Market.Binance), null, TestApiKey, TestApiSecret, server.BaseUrl, rateGate)
            {
                ExternalOrderLookupTimeout = TimeSpan.FromMilliseconds(150)
            };

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            client.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            var sw = Stopwatch.StartNew();
            var result = await client.IsOrderInAccountScopeAsync("BTCUSDT", "4002");
            sw.Stop();

            Assert.IsFalse(result);
            Assert.AreEqual(1, warnings.Count);
            Assert.IsEmpty(server.Requests);
            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(2));
        }

        [Test]
        public async Task ActiveTradingConsumption_ReservesHeadroomFromExternalOrderVerification()
        {
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/order")
                {
                    return (200, "{\"symbol\":\"BTCUSDT\",\"orderId\":4010,\"status\":\"NEW\",\"isIsolated\":false}");
                }
                return (404, string.Empty);
            });

            // 8 permits / 10s -> 4 permits (50%) always reserved for trading; maxTotalForLookup = 4
            using var rateGate = new RateGate(8, TimeSpan.FromSeconds(10));
            using var client = new BinanceCrossMarginRestApiClient(
                new SymbolPropertiesDatabaseSymbolMapper(Market.Binance), null, TestApiKey, TestApiSecret, server.BaseUrl, rateGate)
            {
                ExternalOrderLookupTimeout = TimeSpan.FromSeconds(5)
            };

            var warnings = new ConcurrentQueue<BrokerageMessageEvent>();
            client.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Enqueue(e);
                }
            };

            // Trading uses 4 of the 8 permits, leaving exactly the 4-permit trading reserve
            for (var i = 0; i < 4; i++)
            {
                client.GetCashBalance();
            }

            // External order verification must fail fast without consuming any reserved trading permits
            var lookupSw = Stopwatch.StartNew();
            var verified = await client.IsOrderInAccountScopeAsync("BTCUSDT", "4010");
            lookupSw.Stop();

            Assert.IsFalse(verified);
            Assert.AreEqual(1, warnings.Count);
            Assert.Less(lookupSw.Elapsed, TimeSpan.FromSeconds(1));
            Assert.IsEmpty(server.Requests.Where(r => r.Path == "/sapi/v1/margin/order"),
                "Verification must not spend permits inside the reserved trading headroom.");

            // All 4 remaining permits must still be immediately available for trading calls
            var tradingSw = Stopwatch.StartNew();
            for (var i = 0; i < 4; i++)
            {
                client.GetCashBalance();
            }
            tradingSw.Stop();

            Assert.Less(tradingSw.Elapsed, TimeSpan.FromSeconds(1),
                $"All 4 reserved trading permits should succeed immediately (took {tradingSw.Elapsed.TotalMilliseconds:0}ms).");
            Assert.AreEqual(8, server.Requests.Count);
        }

        private static IEnumerable<TestCaseData> MarginV2NonExecutionPayloads
        {
            get
            {
                yield return new TestCaseData("{\"e\":\"marginLevelChange\",\"E\":1790000000000,\"l\":\"2.50000000\",\"s\":\"NORMAL\"}")
                    .SetArgDisplayNames("marginLevelChange");
                yield return new TestCaseData("{\"e\":\"liabilityChange\",\"E\":1790000000000,\"a\":\"USDT\",\"t\":\"BORROW\",\"T\":1790000000000,\"p\":\"100.0\",\"i\":\"0.01\"}")
                    .SetArgDisplayNames("liabilityChange");
                yield return new TestCaseData("{\"e\":\"eventStreamTerminated\",\"E\":1790000000000}")
                    .SetArgDisplayNames("eventStreamTerminated");
                yield return new TestCaseData("{\"e\":\"outboundAccountPosition\",\"E\":1790000000000,\"u\":1790000000000,\"B\":[{\"a\":\"USDT\",\"f\":\"100\",\"l\":\"0\"}]}")
                    .SetArgDisplayNames("outboundAccountPosition");
                yield return new TestCaseData("{\"e\":\"balanceUpdate\",\"E\":1790000000000,\"a\":\"USDT\",\"d\":\"100.0\",\"T\":1790000000000}")
                    .SetArgDisplayNames("balanceUpdate");
                yield return new TestCaseData("{\"e\":\"listStatus\",\"E\":1790000000000,\"s\":\"BTCUSDT\",\"g\":1,\"c\":\"OCO\",\"l\":\"EXEC_STARTED\",\"L\":\"EXECUTING\",\"r\":\"NONE\",\"C\":\"abc\",\"T\":1790000000000,\"O\":[]}")
                    .SetArgDisplayNames("listStatus");
            }
        }

        [TestCaseSource(nameof(MarginV2NonExecutionPayloads))]
        public void MarginV2NonExecutionEvents_AreIgnoredCleanly(string payload)
        {
            Assert.IsFalse(BinanceBrokerage.TryGetExecution(JObject.Parse(payload), out _, out _));

            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, "{\"listenKey\":\"keyA\"}");
                }
                if (req.Method == "DELETE" && req.Path == "/sapi/v2/margin/listen-key")
                {
                    return (200, string.Empty);
                }
                if (req.Method == "GET" && req.Path == "/sapi/v1/margin/account")
                {
                    return (200, "{\"userAssets\":[]}");
                }
                return (500, "unexpected request");
            });

            var fakeWs = new FakeWebSocket();
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Margin, Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance));
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Add(e);
            var notified = false;
            brokerage.NewBrokerageOrderNotification += (_, _) => notified = true;

            brokerage.GetCashBalance();
            fakeWs.SimulateMessage(payload);

            Assert.IsFalse(notified);
            Assert.IsEmpty(messages);
            Assert.IsEmpty(server.Requests.Where(r => r.Path == "/sapi/v1/margin/order"));
        }

        [Test]
        public void GlobalSpotCash_KeepsWsApiSignatureRoutingAndNoMarginLookup()
        {
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "GET" && req.Path == "/api/v3/account")
                {
                    return (200, "{\"balances\":[{\"asset\":\"USDT\",\"free\":\"100\",\"locked\":\"0\"}]}");
                }
                return (500, $"unexpected {req.Method} {req.Path}");
            });

            var fakeWs = new FakeWebSocket();
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Cash, Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance));
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var notifiedOrders = new List<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) => notifiedOrders.Add(e.Order);

            var balances = brokerage.GetCashBalance();
            Assert.AreEqual(1, balances.Count);
            Assert.IsInstanceOf<BinanceGlobalSpotRestApiClient>(brokerage.ExposedApiClient);
            Assert.AreEqual(new[] { SpotOrderWsUrl }, fakeWs.ConnectedUrls);
            Assert.AreEqual(1, fakeWs.SentMessages.Count);
            Assert.AreEqual("userDataStream.subscribe.signature", JObject.Parse(fakeWs.SentMessages[0]).Value<string>("method"));

            // Untracked external NEW on Cash notifies immediately without any REST order lookup
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "9001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
            Assert.AreEqual(1, notifiedOrders.Count);
            Assert.AreEqual(1, server.Requests.Count, "Only GET /api/v3/account should have been called.");
        }

        [Test]
        public void BinanceUS_KeepsStandardListenKeyRoutingAndFormBody()
        {
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/api/v3/userDataStream")
                {
                    return (200, "{\"listenKey\":\"usKey\"}");
                }
                if ((req.Method == "PUT" || req.Method == "DELETE") && req.Path == "/api/v3/userDataStream")
                {
                    return (200, "{}");
                }
                if (req.Method == "GET" && req.Path == "/api/v3/account")
                {
                    return (200, "{\"balances\":[]}");
                }
                return (500, $"unexpected {req.Method} {req.Path}");
            });

            var fakeWs = new FakeWebSocket();
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Cash, Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.BinanceUS));
            using var brokerage = new TestableUSBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, BinanceUSWsUrl, algorithm.Object, fakeWs);

            var notifiedOrders = new List<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) => notifiedOrders.Add(e.Order);

            brokerage.GetCashBalance();

            Assert.AreEqual(typeof(BinanceSpotRestApiClient), brokerage.ExposedApiClient.GetType());
            Assert.AreEqual(new[] { $"{BinanceUSWsUrl}/usKey" }, fakeWs.ConnectedUrls);
            Assert.IsEmpty(fakeWs.SentMessages);

            Assert.IsTrue(brokerage.ExposedApiClient.SessionKeepAlive());
            var putReq = server.Requests.Single(r => r.Method == "PUT" && r.Path == "/api/v3/userDataStream");
            Assert.AreEqual("listenKey=usKey", putReq.Body);

            // External order does not trigger margin lookup
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "9002", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));
            Assert.AreEqual(1, notifiedOrders.Count);

            brokerage.Disconnect();
            var deleteReq = server.Requests.Single(r => r.Method == "DELETE" && r.Path == "/api/v3/userDataStream");
            Assert.AreEqual("listenKey=usKey", deleteReq.Body);
            Assert.IsNull(brokerage.ExposedApiClient.SessionId);
        }

        [Test]
        public void BinanceFutures_KeepsStandardListenKeyRoutingAndFormBody()
        {
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/fapi/v1/listenKey")
                {
                    return (200, "{\"listenKey\":\"futKey\"}");
                }
                if ((req.Method == "PUT" || req.Method == "DELETE") && req.Path == "/fapi/v1/listenKey")
                {
                    return (200, "{}");
                }
                if (req.Method == "GET" && req.Path == "/fapi/v2/account")
                {
                    return (200, "{\"assets\":[]}");
                }
                return (500, $"unexpected {req.Method} {req.Path}");
            });

            var fakeWs = new FakeWebSocket();
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Margin, Symbol.Create("BTCUSDT", SecurityType.CryptoFuture, Market.Binance));
            using var brokerage = new TestableFuturesBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, FuturesWsUrl, algorithm.Object, fakeWs);

            brokerage.GetCashBalance();

            Assert.AreEqual(typeof(BinanceFuturesRestApiClient), brokerage.ExposedApiClient.GetType());
            Assert.AreEqual(new[] { $"{FuturesWsUrl}/futKey" }, fakeWs.ConnectedUrls);
            Assert.IsEmpty(fakeWs.SentMessages);

            Assert.IsTrue(brokerage.ExposedApiClient.SessionKeepAlive());
            var putReq = server.Requests.Single(r => r.Method == "PUT" && r.Path == "/fapi/v1/listenKey");
            Assert.AreEqual("listenKey=futKey", putReq.Body);

            brokerage.Disconnect();
            var deleteReq = server.Requests.Single(r => r.Method == "DELETE" && r.Path == "/fapi/v1/listenKey");
            Assert.AreEqual("listenKey=futKey", deleteReq.Body);
            Assert.IsNull(brokerage.ExposedApiClient.SessionId);
        }

        [Test]
        public void BinanceCoinFutures_KeepsStandardListenKeyRoutingAndFormBody()
        {
            using var server = new LocalHttpServer(req =>
            {
                if (req.Method == "POST" && req.Path == "/dapi/v1/listenKey")
                {
                    return (200, "{\"listenKey\":\"coinKey\"}");
                }
                if ((req.Method == "PUT" || req.Method == "DELETE") && req.Path == "/dapi/v1/listenKey")
                {
                    return (200, "{}");
                }
                if (req.Method == "GET" && req.Path == "/dapi/v1/account")
                {
                    return (200, "{\"assets\":[]}");
                }
                return (500, $"unexpected {req.Method} {req.Path}");
            });

            var fakeWs = new FakeWebSocket();
            var (algorithm, _) = CreateMockAlgorithm(AccountType.Margin, Symbol.Create("BTCUSD", SecurityType.CryptoFuture, Market.Binance));
            using var brokerage = new TestableCoinFuturesBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, CoinFuturesWsUrl, algorithm.Object, fakeWs);

            brokerage.GetCashBalance();

            Assert.AreEqual(typeof(BinanceCoinFuturesRestApiClient), brokerage.ExposedApiClient.GetType());
            Assert.AreEqual(new[] { $"{CoinFuturesWsUrl}/coinKey" }, fakeWs.ConnectedUrls);
            Assert.IsEmpty(fakeWs.SentMessages);

            Assert.IsTrue(brokerage.ExposedApiClient.SessionKeepAlive());
            var putReq = server.Requests.Single(r => r.Method == "PUT" && r.Path == "/dapi/v1/listenKey");
            Assert.AreEqual("listenKey=coinKey", putReq.Body);

            brokerage.Disconnect();
            var deleteReq = server.Requests.Single(r => r.Method == "DELETE" && r.Path == "/dapi/v1/listenKey");
            Assert.AreEqual("listenKey=coinKey", deleteReq.Body);
            Assert.IsNull(brokerage.ExposedApiClient.SessionId);
        }

        private static void AssertValidSignedCrossMarginOrderQuery(RecordedRequest req, string expectedApiKey, string apiSecret)
        {
            Assert.AreEqual(expectedApiKey, req.ApiKeyHeader);
            Assert.IsEmpty(req.Body, "GET /sapi/v1/margin/order must pass parameters in the query string, not the body.");
            Assert.IsTrue(req.QueryParams.ContainsKey("symbol"));
            Assert.IsTrue(req.QueryParams.ContainsKey("orderId"));
            Assert.AreEqual("FALSE", req.QueryParams["isIsolated"]);
            Assert.IsTrue(req.QueryParams.ContainsKey("timestamp"));
            Assert.IsTrue(req.QueryParams.ContainsKey("signature"));

            // Verify HMAC-SHA256 signature matches the exact query string sent before &signature=...
            var rawQuery = req.Query.TrimStart('?');
            var sigIdx = rawQuery.LastIndexOf("&signature=", StringComparison.Ordinal);
            Assert.Greater(sigIdx, 0, $"Expected &signature= at end of query string: {rawQuery}");
            var signedPayload = rawQuery.Substring(0, sigIdx);
            var expectedSignature = BinanceExtensions.GetAuthenticationToken(apiSecret, signedPayload);
            Assert.AreEqual(expectedSignature, req.QueryParams["signature"]);
        }

        private static string BuildExecutionReport(
            string symbol,
            string orderId,
            string orderType,
            string side,
            string execType,
            string orderStatus,
            string qty,
            string lastQty,
            string lastPrice)
        {
            return $@"{{
                ""e"": ""executionReport"",
                ""E"": 1700000000000,
                ""s"": ""{symbol}"",
                ""S"": ""{side}"",
                ""o"": ""{orderType}"",
                ""q"": ""{qty}"",
                ""p"": ""{lastPrice}"",
                ""P"": ""0"",
                ""x"": ""{execType}"",
                ""X"": ""{orderStatus}"",
                ""i"": ""{orderId}"",
                ""l"": ""{lastQty}"",
                ""z"": ""{lastQty}"",
                ""L"": ""{lastPrice}"",
                ""n"": ""0"",
                ""T"": 1700000000000,
                ""t"": 1
            }}";
        }

        private static T WithOrderId<T>(T order, int id) where T : Order
        {
            typeof(Order).GetProperty(nameof(Order.Id)).SetValue(order, id);
            return order;
        }

        private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (condition())
                {
                    return true;
                }
                Thread.Sleep(10);
            }
            return condition();
        }

        private static (Mock<IAlgorithm> Algorithm, FakeOrderProcessor OrderProcessor, SecurityPortfolioManager Portfolio)
            CreateMockAlgorithmWithCryptoPortfolio(AccountType accountType, Symbol cryptoSymbol)
        {
            var securities = new SecurityManager(new TimeKeeper(DateTime.UtcNow, TimeZones.Utc));
            var transactions = new SecurityTransactionManager(null, securities);
            var orderProcessor = new FakeOrderProcessor();
            transactions.SetOrderProcessor(orderProcessor);

            var portfolio = new SecurityPortfolioManager(securities, transactions, new AlgorithmSettings());
            portfolio.SetCash("USDT", 0, 1m);
            portfolio.SetCash("BTC", 0, 64500m);

            var config = new SubscriptionDataConfig(
                typeof(TradeBar),
                cryptoSymbol,
                Resolution.Minute,
                TimeZones.Utc,
                TimeZones.Utc,
                true,
                false,
                false);
            var symbolProperties = new SymbolProperties("BTCUSDT", "USDT", 1m, 0.01m, 0.00001m, string.Empty);
            var crypto = new Crypto(
                SecurityExchangeHours.AlwaysOpen(TimeZones.Utc),
                portfolio.CashBook["USDT"],
                portfolio.CashBook["BTC"],
                config,
                symbolProperties,
                portfolio.CashBook,
                RegisteredSecurityDataTypesProvider.Null);
            securities.Add(cryptoSymbol, crypto);

            var algorithm = new Mock<IAlgorithm>();
            algorithm.Setup(a => a.Transactions).Returns(transactions);
            algorithm.Setup(a => a.Securities).Returns(securities);
            algorithm.Setup(a => a.BrokerageModel).Returns(new BinanceBrokerageModel(accountType));
            algorithm.Setup(a => a.Portfolio).Returns(portfolio);

            return (algorithm, orderProcessor, portfolio);
        }

        private static (Mock<IAlgorithm> Algorithm, FakeOrderProcessor OrderProcessor) CreateMockAlgorithm(AccountType accountType, params Symbol[] symbols)
        {
            var securities = new SecurityManager(new TimeKeeper(DateTime.UtcNow, TimeZones.Utc));
            foreach (var symbol in symbols)
            {
                securities.Add(symbol, BinanceBrokerageTests.CreateSecurity(symbol));
            }
            var transactions = new SecurityTransactionManager(null, securities);
            var orderProcessor = new FakeOrderProcessor();
            transactions.SetOrderProcessor(orderProcessor);

            var algorithm = new Mock<IAlgorithm>();
            algorithm.Setup(a => a.Transactions).Returns(transactions);
            algorithm.Setup(a => a.Securities).Returns(securities);
            algorithm.Setup(a => a.BrokerageModel).Returns(new BinanceBrokerageModel(accountType));
            algorithm.Setup(a => a.Portfolio).Returns(new SecurityPortfolioManager(securities, transactions, new AlgorithmSettings()));

            return (algorithm, orderProcessor);
        }

        private sealed class FakeWebSocket : IWebSocket
        {
            private readonly Action<FakeWebSocket> _onAfterOpen;
            private string _currentUrl;

            public FakeWebSocket(Action<FakeWebSocket> onAfterOpen = null)
            {
                _onAfterOpen = onAfterOpen;
            }

            public List<string> ConnectedUrls { get; } = new();
            public List<string> SentMessages { get; } = new();
            public int ConnectCount => ConnectedUrls.Count;
            public bool IsOpen { get; private set; }

            public event EventHandler<WebSocketMessage> Message;
            public event EventHandler<WebSocketCloseData> Closed;
            public event EventHandler<WebSocketError> Error;
            public event EventHandler Open;

            public void Initialize(string url, string sessionToken = null)
            {
                _currentUrl = url;
            }

            public void Connect()
            {
                ConnectedUrls.Add(_currentUrl);
                IsOpen = true;
                Open?.Invoke(this, EventArgs.Empty);
                _onAfterOpen?.Invoke(this);
            }

            public void Close()
            {
                if (!IsOpen)
                {
                    return;
                }
                IsOpen = false;
                Closed?.Invoke(this, new WebSocketCloseData(0, string.Empty, true));
            }

            public void Send(string data)
            {
                SentMessages.Add(data);
            }

            public void SimulateMessage(string json)
            {
                Message?.Invoke(this, new WebSocketMessage(this, new WebSocketClientWrapper.TextMessage { Message = json }));
            }
        }

        private sealed class TestableCrossMarginBrokerage : BinanceBrokerage
        {
            private readonly IWebSocket _fakeWebSocket;
            private readonly string _restApiUrl;

            public BinanceBaseRestApiClient ExposedApiClient => ApiClient;

            public TestableCrossMarginBrokerage(
                string apiKey, string apiSecret, string restApiUrl, string dataWsUrl, string orderWsUrl, IAlgorithm algorithm, IWebSocket fakeWebSocket)
                : base(Market.Binance)
            {
                _fakeWebSocket = fakeWebSocket;
                _restApiUrl = restApiUrl;
                Initialize(dataWsUrl, orderWsUrl, restApiUrl, apiKey, apiSecret, algorithm, new AggregationManager(), new LiveNodePacket(), Market.Binance);
            }

            internal override IWebSocket CreateWebSocket() => _fakeWebSocket;

            protected override BinanceBaseRestApiClient GetApiClient(ISymbolMapper symbolMapper, ISecurityProvider securityProvider,
                string restApiUrl, string apiKey, string apiSecret, RateGate rateGate)
            {
                return base.GetApiClient(symbolMapper, securityProvider, restApiUrl ?? _restApiUrl, apiKey, apiSecret, rateGate);
            }
        }

        private sealed class TestableUSBrokerage : BinanceUSBrokerage
        {
            private readonly IWebSocket _fakeWebSocket;

            public BinanceBaseRestApiClient ExposedApiClient => ApiClient;

            public TestableUSBrokerage(
                string apiKey, string apiSecret, string restApiUrl, string wsUrl, IAlgorithm algorithm, IWebSocket fakeWebSocket)
            {
                _fakeWebSocket = fakeWebSocket;
                Initialize(wsUrl, wsUrl, restApiUrl, apiKey, apiSecret, algorithm, new AggregationManager(), new LiveNodePacket(), Market.BinanceUS);
            }

            internal override IWebSocket CreateWebSocket() => _fakeWebSocket;
        }

        private sealed class TestableFuturesBrokerage : BinanceFuturesBrokerage
        {
            private readonly IWebSocket _fakeWebSocket;

            public BinanceBaseRestApiClient ExposedApiClient => ApiClient;

            public TestableFuturesBrokerage(
                string apiKey, string apiSecret, string restApiUrl, string wsUrl, IAlgorithm algorithm, IWebSocket fakeWebSocket)
            {
                _fakeWebSocket = fakeWebSocket;
                Initialize(wsUrl, wsUrl, restApiUrl, apiKey, apiSecret, algorithm, new AggregationManager(), new LiveNodePacket(), Market.Binance);
            }

            internal override IWebSocket CreateWebSocket() => _fakeWebSocket;
        }

        private sealed class TestableCoinFuturesBrokerage : BinanceCoinFuturesBrokerage
        {
            private readonly IWebSocket _fakeWebSocket;

            public BinanceBaseRestApiClient ExposedApiClient => ApiClient;

            public TestableCoinFuturesBrokerage(
                string apiKey, string apiSecret, string restApiUrl, string wsUrl, IAlgorithm algorithm, IWebSocket fakeWebSocket)
            {
                _fakeWebSocket = fakeWebSocket;
                Initialize(wsUrl, wsUrl, restApiUrl, apiKey, apiSecret, algorithm, new AggregationManager(), new LiveNodePacket(), Market.Binance);
            }

            internal override IWebSocket CreateWebSocket() => _fakeWebSocket;
        }

        private sealed record RecordedRequest(
            string Method,
            string Path,
            string Query,
            Dictionary<string, string> QueryParams,
            string ApiKeyHeader,
            long ContentLength,
            string Body);

        private sealed class LocalHttpServer : IDisposable
        {
            private readonly HttpListener _listener;
            private readonly Action<HttpListenerContext, RecordedRequest, CancellationToken> _handler;
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;

            public string BaseUrl { get; }
            public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

            public LocalHttpServer(Func<RecordedRequest, (int StatusCode, string Body)> handler)
                : this((context, recorded, _) =>
                {
                    var (statusCode, responseBody) = handler(recorded);
                    context.Response.StatusCode = statusCode;
                    if (!string.IsNullOrEmpty(responseBody))
                    {
                        var bytes = Encoding.UTF8.GetBytes(responseBody);
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = bytes.Length;
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    }
                    context.Response.Close();
                })
            {
            }

            public LocalHttpServer(Action<HttpListenerContext, RecordedRequest, CancellationToken> handler)
            {
                _handler = handler;
                var port = GetFreeTcpPort();
                BaseUrl = $"http://127.0.0.1:{port}";
                _listener = new HttpListener();
                _listener.Prefixes.Add($"{BaseUrl}/");
                _listener.Start();
                _loop = Task.Run(ListenLoop);
            }

            private static int GetFreeTcpPort()
            {
                using var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                return ((IPEndPoint)tcp.LocalEndpoint).Port;
            }

            private async Task ListenLoop()
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    _ = Task.Run(() => HandleContext(context));
                }
            }

            private void HandleContext(HttpListenerContext context)
            {
                try
                {
                    string body;
                    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    {
                        body = reader.ReadToEnd();
                    }

                    var queryParams = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var key in context.Request.QueryString.AllKeys)
                    {
                        if (key != null)
                        {
                            queryParams[key] = context.Request.QueryString[key];
                        }
                    }

                    var recorded = new RecordedRequest(
                        context.Request.HttpMethod,
                        context.Request.Url.AbsolutePath,
                        context.Request.Url.Query ?? string.Empty,
                        queryParams,
                        context.Request.Headers["X-MBX-APIKEY"],
                        context.Request.ContentLength64,
                        body);
                    Requests.Enqueue(recorded);

                    _handler(context, recorded, _cts.Token);
                }
                catch
                {
                    try { context.Response.Abort(); } catch { }
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                try { _listener.Stop(); } catch { }
                try { _listener.Close(); } catch { }
                try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
                _cts.Dispose();
            }
        }
    }
}
