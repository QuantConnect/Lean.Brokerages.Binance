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
            var verifiedSignedQueries = new List<RecordedRequest>();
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
                    verifiedSignedQueries.Add(req);
                    AssertValidSignedCrossMarginOrderQuery(req, TestApiKey, TestApiSecret);

                    var orderId = req.QueryParams["orderId"];
                    return orderId switch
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
                }
                return (404, string.Empty);
            });

            var fakeWs = new FakeWebSocket();
            var btcUsdt = Symbol.Create("BTCUSDT", SecurityType.Crypto, Market.Binance);
            var (algorithm, orderProcessor) = CreateMockAlgorithm(AccountType.Margin, btcUsdt);
            using var brokerage = new TestableCrossMarginBrokerage(
                TestApiKey, TestApiSecret, server.BaseUrl, SpotDataWsUrl, SpotOrderWsUrl, algorithm.Object, fakeWs);

            var warnings = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Add(e);
                }
            };

            var nextExternalOrderId = 100;
            var notifiedOrders = new List<Order>();
            brokerage.NewBrokerageOrderNotification += (_, e) =>
            {
                notifiedOrders.Add(e.Order);
                WithOrderId(e.Order, nextExternalOrderId++);
                orderProcessor.AddOrder(e.Order);
            };

            var orderEvents = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);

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

            // 2. External Cross Margin market order (already filled before lookup runs) -> notified + filled
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2001", "MARKET", "BUY", "NEW", "NEW", "0.25", "0", "0"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2001", "MARKET", "BUY", "TRADE", "FILLED", "0.25", "0.25", "64000"));

            Assert.AreEqual(1, verifiedSignedQueries.Count);
            Assert.AreEqual("BTCUSDT", verifiedSignedQueries[0].QueryParams["symbol"]);
            Assert.AreEqual("2001", verifiedSignedQueries[0].QueryParams["orderId"]);
            Assert.AreEqual("FALSE", verifiedSignedQueries[0].QueryParams["isIsolated"]);
            Assert.AreEqual(1, notifiedOrders.Count);
            Assert.AreEqual("2001", notifiedOrders[0].BrokerId.Single());
            Assert.IsTrue(orderEvents.Any(e => e.OrderId == 100 && e.Status == OrderStatus.Submitted));
            Assert.IsTrue(orderEvents.Any(e => e.OrderId == 100 && e.Status == OrderStatus.Filled && e.FillQuantity == 0.25m));

            // 3. Isolated order (-2013) + follow-up fill -> skipped silently, no notification, no warning
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2002", "MARKET", "BUY", "NEW", "NEW", "0.5", "0", "0"));
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2002", "MARKET", "BUY", "TRADE", "FILLED", "0.5", "0.5", "64000"));

            // 4. Isolated-only pair (-3028) -> skipped silently, no notification, no warning
            fakeWs.SimulateMessage(BuildExecutionReport("ETHUSDT", "2003", "LIMIT", "SELL", "NEW", "NEW", "1", "0", "3500"));

            // 5. Defensive isIsolated: true -> skipped silently, no notification, no warning
            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "2004", "LIMIT", "BUY", "NEW", "NEW", "0.1", "0", "60000"));

            Assert.AreEqual(4, verifiedSignedQueries.Count);
            Assert.AreEqual(1, notifiedOrders.Count, "Only the cross-margin external order should be notified.");
            Assert.IsEmpty(warnings, "Confirmed isolated orders must be skipped without warnings.");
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

            var warnings = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Add(e);
                }
            };

            var notificationFired = false;
            brokerage.NewBrokerageOrderNotification += (_, _) => notificationFired = true;

            brokerage.GetCashBalance();

            fakeWs.SimulateMessage(BuildExecutionReport("BTCUSDT", "3001", "LIMIT", "BUY", "NEW", "NEW", "1", "0", "60000"));

            Assert.IsFalse(notificationFired, "Unverifiable external orders must not be notified.");
            Assert.AreEqual(1, warnings.Count, "Unverifiable external orders must emit a warning.");
            Assert.AreEqual(1, server.Requests.Count(r => r.Method == "GET" && r.Path == "/sapi/v1/margin/order"),
                "External order lookup must be single-attempt (no 429 retry sleeps under message lock).");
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

            var warnings = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Add(e);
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
            }
            finally
            {
                releaseServer.Set();
            }
            sw.Stop();

            Assert.IsFalse(notificationFired);
            Assert.AreEqual(1, warnings.Count);
            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(3), "External order lookup must be bounded and must not block message processing.");
        }

        [Test]
        public void UnverifiableExternalMarginOrder_ExhaustedRateLimiterIsBounded_WarnsAndSkips()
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

            var warnings = new List<BrokerageMessageEvent>();
            client.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Warning)
                {
                    warnings.Add(e);
                }
            };

            var sw = Stopwatch.StartNew();
            var result = client.IsOrderInAccountScope("BTCUSDT", "4002");
            sw.Stop();

            Assert.IsFalse(result);
            Assert.AreEqual(1, warnings.Count);
            Assert.IsEmpty(server.Requests);
            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(2));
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

        private static (Mock<IAlgorithm> Algorithm, FakeOrderProcessor OrderProcessor) CreateMockAlgorithm(AccountType accountType, Symbol symbol)
        {
            var securities = new SecurityManager(new TimeKeeper(DateTime.UtcNow, TimeZones.Utc))
            {
                { symbol, BinanceBrokerageTests.CreateSecurity(symbol) }
            };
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
            private string _currentUrl;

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

            public BinanceBaseRestApiClient ExposedApiClient => ApiClient;

            public TestableCrossMarginBrokerage(
                string apiKey, string apiSecret, string restApiUrl, string dataWsUrl, string orderWsUrl, IAlgorithm algorithm, IWebSocket fakeWebSocket)
                : base(Market.Binance)
            {
                _fakeWebSocket = fakeWebSocket;
                Initialize(dataWsUrl, orderWsUrl, restApiUrl, apiKey, apiSecret, algorithm, new AggregationManager(), new LiveNodePacket(), Market.Binance);
            }

            internal override IWebSocket CreateWebSocket() => _fakeWebSocket;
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
            private readonly Func<RecordedRequest, (int StatusCode, string Body)> _handler;
            private readonly CancellationTokenSource _cts = new();
            private readonly Task _loop;

            public string BaseUrl { get; }
            public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

            public LocalHttpServer(Func<RecordedRequest, (int StatusCode, string Body)> handler)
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

                    var (statusCode, responseBody) = _handler(recorded);
                    context.Response.StatusCode = statusCode;
                    if (!string.IsNullOrEmpty(responseBody))
                    {
                        var bytes = Encoding.UTF8.GetBytes(responseBody);
                        context.Response.ContentType = "application/json";
                        context.Response.ContentLength64 = bytes.Length;
                        context.Response.OutputStream.Write(bytes, 0, bytes.Length);
                    }
                    context.Response.Close();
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
