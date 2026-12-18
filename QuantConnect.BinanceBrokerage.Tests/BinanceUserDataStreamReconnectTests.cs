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
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using QuantConnect.Brokerages.Binance.Messages;
using QuantConnect.Data;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Tests.Common.Securities;
using QuantConnect.Util;
using Order = QuantConnect.Orders.Order;

namespace QuantConnect.Brokerages.Binance.Tests
{
    [TestFixture]
    public class BinanceUserDataStreamReconnectTests
    {
        private const string SpotDataWsUrl = "wss://stream.binance.com:9443/ws";
        private const string SpotOrderWsUrl = "wss://ws-api.binance.com:9443/ws-api/v3";
        private const string BinanceUSWsUrl = "wss://stream.binance.us:9443/ws";
        private const string FuturesWsUrl = "wss://fstream.binance.com/private/ws";
        private const string CoinFuturesWsUrl = "wss://dstream.binance.com/ws";

        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        [Test]
        public void GetReconnectBackoffDelayDoublesAndCapsAtMaxWithoutOverflow()
        {
            var initial = TimeSpan.FromSeconds(1);
            var max = TimeSpan.FromSeconds(60);

            Assert.AreEqual(TimeSpan.FromSeconds(1), BinanceBrokerage.GetReconnectBackoffDelay(1, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(2), BinanceBrokerage.GetReconnectBackoffDelay(2, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(4), BinanceBrokerage.GetReconnectBackoffDelay(3, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(8), BinanceBrokerage.GetReconnectBackoffDelay(4, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(16), BinanceBrokerage.GetReconnectBackoffDelay(5, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(32), BinanceBrokerage.GetReconnectBackoffDelay(6, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(60), BinanceBrokerage.GetReconnectBackoffDelay(7, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(60), BinanceBrokerage.GetReconnectBackoffDelay(8, initial, max));
            Assert.AreEqual(TimeSpan.FromSeconds(60), BinanceBrokerage.GetReconnectBackoffDelay(1000, initial, max));
        }

        [Test]
        public void DefaultIntervalsMatchProductionSchedule()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _),
                Market.BinanceUS,
                webSocket,
                restClient);

            Assert.AreEqual(TimeSpan.FromHours(23.5), brokerage.ReconnectInterval);
            Assert.AreEqual(TimeSpan.FromMinutes(30), brokerage.StandardKeepAliveInterval);
            Assert.AreEqual(TimeSpan.FromMinutes(55), brokerage.StandardKeepAliveExpirationWindow);
            Assert.AreEqual(TimeSpan.FromHours(23.5), brokerage.CrossMarginKeepAliveInterval);
            Assert.AreEqual(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5), brokerage.CrossMarginKeepAliveExpirationWindow);
            Assert.AreEqual(TimeSpan.FromSeconds(1), brokerage.KeepAliveRetryInitialDelay);
            Assert.AreEqual(TimeSpan.FromSeconds(60), brokerage.KeepAliveRetryMaxDelay);
            Assert.AreEqual(TimeSpan.FromSeconds(1), brokerage.ReconnectRetryInitialDelay);
            Assert.AreEqual(TimeSpan.FromSeconds(60), brokerage.ReconnectRetryMaxDelay);
        }

        [Test]
        public void DailyRestartRetriesCreateListenKeyFailuresRecoversAndDeliversFill()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);

            var createCalls = 0;
            var recoveredEvent = new ManualResetEventSlim(false);
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "listen-key-1";
                }
                if (call <= 4)
                {
                    throw new InvalidOperationException($"simulated listen-key error #{call}");
                }
                return $"listen-key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(60),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Reconnect)
                {
                    // Slow down next scheduled restart so assertions observe the steady post-recovery state
                    brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                    recoveredEvent.Set();
                }
            };

            var baselineHandlers = webSocket.OpenSubscriberCount;

            // Trigger lazy initialization
            brokerage.GetCashBalance();
            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual($"{BinanceUSWsUrl}/listen-key-1", webSocket.InitializedUrls.Last());

            Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Brokerage did not recover after listen-key failures.");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                "Normal reconnect interval was not restored after recovery.");

            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual(5, Volatile.Read(ref createCalls));
            Assert.AreEqual($"{BinanceUSWsUrl}/listen-key-5", webSocket.InitializedUrls.Last());
            Assert.AreEqual(baselineHandlers, webSocket.OpenSubscriberCount, "WebSocket.Open handlers grew across retries.");

            var messageList = messages.ToList();
            Assert.AreEqual(1, messageList.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messageList.Count(m => m.Type == BrokerageMessageType.Reconnect));
            Assert.AreEqual(0, messageList.Count(m => m.Type == BrokerageMessageType.Error));
            Assert.AreEqual(BrokerageMessageType.Disconnect, messageList[0].Type);
            Assert.AreEqual(BrokerageMessageType.Reconnect, messageList[1].Type);

            // Deliver a fill on the recovered socket and verify Lean receives it
            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);

            webSocket.EmitTextMessage(BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "100.00", "0.5"));

            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
            Assert.AreEqual(order.Id, fills[0].OrderId);
            Assert.AreEqual(0.5m, fills[0].FillQuantity);
            Assert.AreEqual(100m, fills[0].FillPrice);
        }

        [Test]
        public void DailyRestartRetriesConnectFailuresClosesPendingAttemptsAndRestoresNormalIntervalOnlyAfterOpen()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);

            var connectCalls = 0;
            var sawNonNormalIntervalDuringBackoff = false;
            var sawKeepAliveDisarmedDuringBackoff = false;
            var recoveredEvent = new ManualResetEventSlim(false);

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(50),
                StandardKeepAliveInterval = TimeSpan.FromHours(1),
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(25),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(100)
            };

            webSocket.OnConnect = () =>
            {
                var call = Interlocked.Increment(ref connectCalls);
                if (call == 1)
                {
                    webSocket.SimulateOpen();
                    return;
                }

                if (call <= 4)
                {
                    if (call >= 3)
                    {
                        // During retries, normal 23.5h/50ms schedule must not be restored and keepalive must be stopped
                        sawKeepAliveDisarmedDuringBackoff = brokerage.CurrentKeepAliveTimerInterval == null;
                    }
                    // Simulate a pending wrapper attempt (socket stays closed) that fails
                    webSocket.HasPendingAttempt = true;
                    throw new TimeoutException($"connect timeout #{call}");
                }

                brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                webSocket.SimulateOpen();
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Disconnect)
                {
                    sawNonNormalIntervalDuringBackoff = brokerage.CurrentReconnectTimerInterval != TimeSpan.FromHours(23.5);
                }
                else if (e.Type == BrokerageMessageType.Reconnect)
                {
                    recoveredEvent.Set();
                }
            };

            var baselineHandlers = webSocket.OpenSubscriberCount;

            brokerage.GetCashBalance();
            Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Brokerage did not recover after connect failures.");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5)
                && brokerage.CurrentKeepAliveTimerInterval == TimeSpan.FromMinutes(30),
                "Normal timers were not restored after recovery.");

            Assert.IsTrue(sawNonNormalIntervalDuringBackoff);
            Assert.IsTrue(sawKeepAliveDisarmedDuringBackoff);
            Assert.IsFalse(webSocket.HasPendingAttempt, "Pending wrapper attempt was not closed.");
            Assert.GreaterOrEqual(webSocket.CloseWhileNotOpenCount, 3,
                "Close must be called on failed connect attempts even when WebSocket.IsOpen is false.");
            Assert.AreEqual(baselineHandlers, webSocket.OpenSubscriberCount,
                "Temporary ConnectSync Open handler leaked on failed connect attempts.");

            var messageList = messages.ToList();
            Assert.AreEqual(1, messageList.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messageList.Count(m => m.Type == BrokerageMessageType.Reconnect));
            Assert.AreEqual(0, messageList.Count(m => m.Type == BrokerageMessageType.Error));

            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
            webSocket.EmitTextMessage(BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "105.00", "0.25"));

            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DailyRestartCatchesCloseAndStopSessionExceptionsAndRecovers(bool throwInStopSession)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var closeFailureCalls = 0;
            if (throwInStopSession)
            {
                restClient.OnStopSession = () =>
                {
                    if (Interlocked.Increment(ref closeFailureCalls) <= 2)
                    {
                        throw new InvalidOperationException("stop session failed");
                    }
                };
            }
            else
            {
                webSocket.OnClose = () =>
                {
                    if (Interlocked.Increment(ref closeFailureCalls) <= 2)
                    {
                        throw new InvalidOperationException("close failed");
                    }
                };
            }

            var recoveredEvent = new ManualResetEventSlim(false);
            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(50),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Reconnect)
                {
                    brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                    recoveredEvent.Set();
                }
            };

            brokerage.GetCashBalance();
            Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Brokerage did not recover after close failures.");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                "Normal reconnect interval was not restored.");

            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual(throwInStopSession ? 1 : 3, Volatile.Read(ref closeFailureCalls));
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
        }

        [Test]
        public void RealWebSocketClientWrapperRecoversAfterListenKeyOutageAndDeliversFill()
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "123.45", "0.5");
            var connectedPaths = new ConcurrentQueue<string>();
            using var serverCts = new CancellationTokenSource();

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    connectedPaths.Enqueue(path);
                    var wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        using var ws = wsContext.WebSocket;
                        if (path.EndsWith("/key-4", StringComparison.Ordinal))
                        {
                            var bytes = Encoding.UTF8.GetBytes(fillPayload);
                            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);
                        }

                        var buffer = new byte[1024];
                        try
                        {
                            while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                            {
                                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                if (result.MessageType == WebSocketMessageType.Close)
                                {
                                    break;
                                }
                            }
                        }
                        catch
                        {
                            // client closed or aborted
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }
                if (call <= 3)
                {
                    throw new InvalidOperationException($"simulated REST failure #{call}");
                }
                return $"key-{call}";
            };

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            var recoveredEvent = new ManualResetEventSlim(false);
            var fillReceivedEvent = new ManualResetEventSlim(false);
            var fills = new ConcurrentQueue<OrderEvent>();
            var messages = new ConcurrentQueue<BrokerageMessageEvent>();

            try
            {
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    new WebSocketClientWrapper(),
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromMilliseconds(80),
                    StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                    ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(30),
                    ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(80)
                };

                brokerage.Message += (_, e) =>
                {
                    messages.Enqueue(e);
                    if (e.Type == BrokerageMessageType.Reconnect)
                    {
                        brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                        recoveredEvent.Set();
                    }
                };
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceivedEvent.Set();
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(brokerage.IsConnected);

                Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Real WebSocketClientWrapper did not recover.");
                Assert.IsTrue(fillReceivedEvent.Wait(WaitTimeout), "Fill was not received after real WebSocket recovery.");
                WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                    "Normal reconnect interval was not restored.");

                Assert.IsTrue(brokerage.IsConnected);
                Assert.IsTrue(connectedPaths.Any(p => p.EndsWith("/key-1", StringComparison.Ordinal)));
                Assert.IsTrue(connectedPaths.Any(p => p.EndsWith("/key-4", StringComparison.Ordinal)));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));

                var fillList = fills.ToList();
                Assert.AreEqual(1, fillList.Count);
                Assert.AreEqual(OrderStatus.Filled, fillList[0].Status);
                Assert.AreEqual(123.45m, fillList[0].FillPrice);
                Assert.AreEqual(0.5m, fillList[0].FillQuantity);
            }
            finally
            {
                serverCts.Cancel();
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [Test]
        public void KeepAliveRetriesBothFalseAndExceptionWithoutClosingWorkingSocket()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var keepAliveCalls = 0;
            var recovered = new ManualResetEventSlim(false);

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = Timeout.InfiniteTimeSpan,
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(40),
                KeepAliveRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                KeepAliveRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            restClient.OnSessionKeepAlive = () =>
            {
                var call = Interlocked.Increment(ref keepAliveCalls);
                if (call == 1)
                {
                    return false;
                }
                if (call == 2)
                {
                    throw new InvalidOperationException("transient keep-alive error");
                }

                brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                recovered.Set();
                return true;
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Enqueue(e);

            brokerage.GetCashBalance();
            Assert.IsTrue(recovered.Wait(WaitTimeout), "Keep-alive did not succeed on second retry.");
            WaitUntil(() => brokerage.CurrentKeepAliveTimerInterval == TimeSpan.FromMinutes(30),
                "Normal keep-alive interval was not restored after retry succeeded.");

            Assert.AreEqual(3, Volatile.Read(ref keepAliveCalls));
            Assert.AreEqual(0, webSocket.CloseCount, "Working socket must stay open during transient refresh failures.");
            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual(2, messages.Count(m => m.Type == BrokerageMessageType.Warning));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Error));
        }

        [Test]
        public void KeepAliveKeepsOpenSocketAliveThroughProlongedFailuresWhileKeyRemainsValidAndDeliversFills()
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "140.00", "0.75");
            var connectedPaths = new ConcurrentQueue<string>();
            var sendFillDuringOutage = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var serverCts = new CancellationTokenSource();

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    connectedPaths.Enqueue(path);
                    var wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                    _ = Task.Run(async () =>
                    {
                        using var ws = wsContext.WebSocket;
                        try
                        {
                            await sendFillDuringOutage.Task.ConfigureAwait(false);
                            if (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                            {
                                var bytes = Encoding.UTF8.GetBytes(fillPayload);
                                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);
                            }

                            var buffer = new byte[1024];
                            while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                            {
                                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                if (result.MessageType == WebSocketMessageType.Close)
                                {
                                    break;
                                }
                            }
                        }
                        catch
                        {
                            // expected on shutdown
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            var keepAliveCalls = 0;
            var restRecovered = false;
            var fifthFailureReached = new ManualResetEventSlim(false);
            var keepAliveRecovered = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }
                // During a REST outage CreateListenKey would also fail; an open stream with a valid key must not restart
                throw new InvalidOperationException($"REST outage create key failure #{call}");
            };

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            var fills = new ConcurrentQueue<OrderEvent>();
            var fillReceived = new ManualResetEventSlim(false);
            var messages = new ConcurrentQueue<BrokerageMessageEvent>();

            try
            {
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    new WebSocketClientWrapper(),
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromHours(23.5),
                    StandardKeepAliveInterval = TimeSpan.FromMilliseconds(40),
                    // Keep production 55m StandardKeepAliveExpirationWindow default
                    KeepAliveRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                    KeepAliveRetryMaxDelay = TimeSpan.FromMilliseconds(50)
                };

                restClient.OnSessionKeepAlive = () =>
                {
                    var call = Interlocked.Increment(ref keepAliveCalls);
                    if (!Volatile.Read(ref restRecovered))
                    {
                        if (call == 5)
                        {
                            fifthFailureReached.Set();
                        }
                        if (call % 2 == 0)
                        {
                            throw new InvalidOperationException($"REST keep-alive outage #{call}");
                        }
                        return false;
                    }

                    brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                    keepAliveRecovered.Set();
                    return true;
                };

                brokerage.Message += (_, e) => messages.Enqueue(e);
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceived.Set();
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(brokerage.IsConnected);

                // Wait well past 2 retries while REST stays unavailable
                Assert.IsTrue(fifthFailureReached.Wait(WaitTimeout), "Keep-alive did not continue retrying while socket stayed open.");
                Assert.IsTrue(brokerage.IsConnected, "Open user-data stream must stay connected while listen key is still valid.");
                Assert.AreEqual(1, Volatile.Read(ref createCalls), "Valid open stream must not be restarted during transient REST outage.");

                // Deliver a fill over the uninterrupted socket while keep-alive is still failing
                sendFillDuringOutage.TrySetResult(true);
                Assert.IsTrue(fillReceived.Wait(WaitTimeout), "Fill did not arrive on uninterrupted open stream during keep-alive outage.");

                // Restore REST and verify keep-alive recovers in place without closing the socket
                Volatile.Write(ref restRecovered, true);
                Assert.IsTrue(keepAliveRecovered.Wait(WaitTimeout), "Keep-alive did not recover once REST returned.");
                WaitUntil(() => brokerage.CurrentKeepAliveTimerInterval == TimeSpan.FromMinutes(30),
                    "Normal keep-alive interval was not restored after prolonged failures recovered.");

                Assert.IsTrue(brokerage.IsConnected);
                Assert.AreEqual(1, Volatile.Read(ref createCalls));
                Assert.AreEqual(new[] { "/ws/key-1" }, connectedPaths.ToArray());
                Assert.GreaterOrEqual(Volatile.Read(ref keepAliveCalls), 6);

                var messageList = messages.ToList();
                Assert.GreaterOrEqual(messageList.Count(m => m.Type == BrokerageMessageType.Warning), 5);
                Assert.AreEqual(0, messageList.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(0, messageList.Count(m => m.Type == BrokerageMessageType.Reconnect));
                Assert.AreEqual(0, messageList.Count(m => m.Type == BrokerageMessageType.Error));

                var fillList = fills.ToList();
                Assert.AreEqual(1, fillList.Count);
                Assert.AreEqual(OrderStatus.Filled, fillList[0].Status);
                Assert.AreEqual(140m, fillList[0].FillPrice);
                Assert.AreEqual(0.75m, fillList[0].FillQuantity);
            }
            finally
            {
                serverCts.Cancel();
                sendFillDuringOutage.TrySetResult(true);
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void KeepAliveEscalatesImmediatelyToRestartWhenSocketIsAlreadyDown(bool throwException)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);

            var keepAliveCalls = 0;
            var createCalls = 0;
            var restarted = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call >= 2)
                {
                    restarted.Set();
                }
                return $"key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromHours(23.5),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(50),
                // Keep production 55m StandardKeepAliveExpirationWindow default; down socket must restart immediately
                KeepAliveRetryInitialDelay = TimeSpan.FromSeconds(10),
                KeepAliveRetryMaxDelay = TimeSpan.FromSeconds(60)
            };

            restClient.OnSessionKeepAlive = () =>
            {
                var call = Interlocked.Increment(ref keepAliveCalls);
                if (call == 1)
                {
                    if (throwException)
                    {
                        throw new InvalidOperationException("keep-alive failed while socket down");
                    }
                    return false;
                }
                return true;
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Enqueue(e);

            brokerage.GetCashBalance();
            Assert.IsTrue(brokerage.IsConnected);

            // Simulate a peer-dropped socket (IsOpen == false without Closed) before keep-alive fires
            brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
            webSocket.SimulatePeerDrop();
            Assert.IsFalse(webSocket.IsOpen);

            Assert.IsTrue(restarted.Wait(WaitTimeout), "Keep-alive failure on a closed socket did not escalate immediately to restart.");
            WaitUntil(() => brokerage.IsConnected
                && brokerage.CurrentKeepAliveTimerInterval == TimeSpan.FromMinutes(30)
                && brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                "Normal timers were not restored after restarting from a down socket.");

            Assert.AreEqual(1, Volatile.Read(ref keepAliveCalls), "Expected immediate escalation on first failure when socket is down.");
            Assert.AreEqual(2, Volatile.Read(ref createCalls));
            Assert.AreEqual($"{BinanceUSWsUrl}/key-2", webSocket.InitializedUrls.Last());
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Warning));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Error));

            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
            webSocket.EmitTextMessage(BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "112.00", "0.5"));
            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
        }

        [Test]
        public void KeepAliveClampsRetryDelayToExpirationDeadlineBeforeEscalating()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var keepAliveCalls = 0;
            var createCalls = 0;
            var restarted = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call >= 2)
                {
                    restarted.Set();
                }
                return $"key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromHours(23.5),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(40),
                StandardKeepAliveExpirationWindow = TimeSpan.FromMilliseconds(140),
                // Backoff is far larger than the remaining expiration window; retry must clamp to the deadline
                KeepAliveRetryInitialDelay = TimeSpan.FromSeconds(10),
                KeepAliveRetryMaxDelay = TimeSpan.FromSeconds(60)
            };

            restClient.OnSessionKeepAlive = () =>
            {
                Interlocked.Increment(ref keepAliveCalls);
                return false;
            };

            var stopwatch = Stopwatch.StartNew();
            brokerage.GetCashBalance();
            brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
            brokerage.StandardKeepAliveExpirationWindow = TimeSpan.FromMinutes(55);

            Assert.IsTrue(restarted.Wait(TimeSpan.FromSeconds(2)),
                "Keep-alive retry delay overshot the expiration window instead of clamping to it.");
            stopwatch.Stop();

            Assert.Less(stopwatch.Elapsed, TimeSpan.FromSeconds(2));
            Assert.GreaterOrEqual(Volatile.Read(ref keepAliveCalls), 2, "Expected at least one clamped retry at the expiration deadline before restarting.");
            Assert.AreEqual(2, Volatile.Read(ref createCalls));
        }

        [Test]
        public void KeepAliveEscalatesToRestartWhenKeyNearsExpirationAndRecoversThroughBackoff()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);

            var keepAliveCalls = 0;
            var createCalls = 0;
            var recoveredEvent = new ManualResetEventSlim(false);

            restClient.OnSessionKeepAlive = () =>
            {
                var call = Interlocked.Increment(ref keepAliveCalls);
                if (call == 1)
                {
                    return false;
                }
                if (call == 2)
                {
                    throw new InvalidOperationException("refresh error #2");
                }
                return false;
            };

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-initial";
                }
                if (call <= 3)
                {
                    throw new InvalidOperationException($"restart create key failed #{call}");
                }
                return $"key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromHours(23.5),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(40),
                StandardKeepAliveExpirationWindow = TimeSpan.FromMilliseconds(180),
                KeepAliveRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                KeepAliveRetryMaxDelay = TimeSpan.FromMilliseconds(60),
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Reconnect)
                {
                    brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                    brokerage.StandardKeepAliveExpirationWindow = TimeSpan.FromMinutes(55);
                    recoveredEvent.Set();
                }
            };

            brokerage.GetCashBalance();
            Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Escalated restart did not recover.");
            WaitUntil(() => brokerage.CurrentKeepAliveTimerInterval == TimeSpan.FromMinutes(30)
                && brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                "Normal intervals were not restored after keep-alive escalated restart.");

            Assert.GreaterOrEqual(Volatile.Read(ref keepAliveCalls), 3,
                "Expected keep-alive retries while key remained valid before escalating near expiration.");
            Assert.AreEqual(4, Volatile.Read(ref createCalls));
            Assert.AreEqual($"{BinanceUSWsUrl}/key-4", webSocket.InitializedUrls.Last());

            var messageList = messages.ToList();
            Assert.AreEqual(Volatile.Read(ref keepAliveCalls), messageList.Count(m => m.Type == BrokerageMessageType.Warning));
            Assert.AreEqual(1, messageList.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messageList.Count(m => m.Type == BrokerageMessageType.Reconnect));
            Assert.AreEqual(0, messageList.Count(m => m.Type == BrokerageMessageType.Error));

            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
            webSocket.EmitTextMessage(BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "110.00", "1.0"));
            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
        }

        [Test]
        public void WsApiSignatureModeSkipsKeepAliveAndRetriesDailyRestart()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.Binance, out var order, out _);

            var connectCalls = 0;
            var recoveredEvent = new ManualResetEventSlim(false);

            using var brokerage = new TestBinanceBrokerage(
                SpotDataWsUrl,
                SpotOrderWsUrl,
                algorithm,
                Market.Binance,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(50),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(15),
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            webSocket.OnConnect = () =>
            {
                var call = Interlocked.Increment(ref connectCalls);
                if (call == 1)
                {
                    webSocket.SimulateOpen();
                    return;
                }
                if (call <= 3)
                {
                    throw new InvalidOperationException($"signature ws connect failed #{call}");
                }

                brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                webSocket.SimulateOpen();
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Reconnect)
                {
                    recoveredEvent.Set();
                }
            };

            brokerage.GetCashBalance();
            Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval, "Signature mode must skip keep-alive.");

            Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Signature mode restart did not recover.");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                "Normal reconnect interval was not restored in signature mode.");

            Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval);
            Assert.AreEqual(0, restClient.CreateListenKeyCalls, "Signature mode must not call CreateListenKey.");
            Assert.AreEqual(0, restClient.SessionKeepAliveCalls, "Signature mode must not call SessionKeepAlive.");
            Assert.AreEqual(2, webSocket.SentMessages.Count(m => m.Contains("userDataStream.subscribe.signature", StringComparison.Ordinal)));
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));

            // Deliver WS-API envelope fill
            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
            webSocket.EmitTextMessage($"{{\"subscriptionId\":1,\"event\":{BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "120.00", "0.5")}}}");
            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
        }

        [Test]
        public void CrossMarginModeRetriesFailedSubscribeKeepAliveAndRecoversViaRestart()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Margin, Market.Binance, out var order, out _);

            var sendFailDuringKeepAlive = true;
            var keepAliveCalls = 0;
            var createCalls = 0;
            var restartCompleted = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () => $"margin-token-{Interlocked.Increment(ref createCalls)}";
            restClient.OnSessionKeepAlive = () =>
            {
                Interlocked.Increment(ref keepAliveCalls);
                return true;
            };

            using var brokerage = new TestBinanceBrokerage(
                SpotDataWsUrl,
                SpotOrderWsUrl,
                algorithm,
                Market.Binance,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromHours(23.5),
                CrossMarginKeepAliveInterval = TimeSpan.FromMilliseconds(40),
                CrossMarginKeepAliveExpirationWindow = TimeSpan.FromMilliseconds(160),
                KeepAliveRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                KeepAliveRetryMaxDelay = TimeSpan.FromMilliseconds(60),
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            webSocket.OnSend = payload =>
            {
                // Allow initial startup subscribe; fail sends triggered during keep-alive until escalated restart opens
                if (sendFailDuringKeepAlive && Volatile.Read(ref keepAliveCalls) > 0 && Volatile.Read(ref createCalls) == 1)
                {
                    throw new InvalidOperationException("ws send failed during margin keep-alive");
                }

                if (Volatile.Read(ref createCalls) >= 2 && payload.Contains("margin-token-2", StringComparison.Ordinal))
                {
                    brokerage.CrossMarginKeepAliveInterval = TimeSpan.FromHours(23.5);
                    brokerage.CrossMarginKeepAliveExpirationWindow = TimeSpan.FromHours(24) - TimeSpan.FromMinutes(5);
                    sendFailDuringKeepAlive = false;
                    restartCompleted.Set();
                }
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Enqueue(e);

            brokerage.GetCashBalance();
            Assert.IsTrue(restartCompleted.Wait(WaitTimeout), "Cross Margin keep-alive did not escalate and recover.");
            WaitUntil(() => brokerage.CurrentCrossMarginTimersRestored(),
                "Cross Margin normal timers were not restored.");

            Assert.GreaterOrEqual(Volatile.Read(ref keepAliveCalls), 3);
            Assert.AreEqual(2, Volatile.Read(ref createCalls));
            Assert.AreEqual(Volatile.Read(ref keepAliveCalls), messages.Count(m => m.Type == BrokerageMessageType.Warning));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));

            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
            webSocket.EmitTextMessage(BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "95.00", "0.4"));
            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
        }

        [TestCase("BinanceUS")]
        [TestCase("BinanceFutures")]
        [TestCase("BinanceCoinFutures")]
        public void AllSubclassBrokeragesRecoverAndDeliverFillsAfterRestartFailure(string brokerageKind)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var market = brokerageKind == "BinanceUS" ? Market.BinanceUS : Market.Binance;
            var securityType = brokerageKind == "BinanceUS" ? SecurityType.Crypto : SecurityType.CryptoFuture;
            var ticker = brokerageKind == "BinanceCoinFutures" ? "BTCUSD" : "BTCUSDT";
            var algorithm = CreateAlgorithm(AccountType.Margin, market, out var order, out _, securityType, ticker);

            var createCalls = 0;
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 2)
                {
                    throw new InvalidOperationException("transient restart error");
                }
                return $"key-{call}";
            };

            BinanceBrokerage brokerage = brokerageKind switch
            {
                "BinanceUS" => new TestBinanceUSBrokerage(BinanceUSWsUrl, algorithm, webSocket, restClient),
                "BinanceFutures" => new TestBinanceFuturesBrokerage(FuturesWsUrl, algorithm, webSocket, restClient),
                "BinanceCoinFutures" => new TestBinanceCoinFuturesBrokerage(CoinFuturesWsUrl, algorithm, webSocket, restClient),
                _ => throw new ArgumentOutOfRangeException(nameof(brokerageKind))
            };

            using (brokerage)
            {
                brokerage.ReconnectInterval = TimeSpan.FromMilliseconds(50);
                brokerage.StandardKeepAliveInterval = Timeout.InfiniteTimeSpan;
                brokerage.ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20);
                brokerage.ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60);

                var recoveredEvent = new ManualResetEventSlim(false);
                var messages = new ConcurrentQueue<BrokerageMessageEvent>();
                brokerage.Message += (_, e) =>
                {
                    messages.Enqueue(e);
                    if (e.Type == BrokerageMessageType.Reconnect)
                    {
                        brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                        recoveredEvent.Set();
                    }
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), $"{brokerageKind} did not recover.");
                WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                    $"{brokerageKind} did not restore normal reconnect interval.");

                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));

                var fills = new List<OrderEvent>();
                brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
                var payload = securityType == SecurityType.CryptoFuture
                    ? BuildFuturesFillJson(order.BrokerId[0], ticker, "50000", "1")
                    : BuildSpotFillJson(order.BrokerId[0], ticker, "50000", "1");
                webSocket.EmitTextMessage(payload);

                Assert.AreEqual(1, fills.Count);
                Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
            }
        }

        [Test]
        public void KeepAliveAndRestartNeverOverlapAndPrioritizeRestartWhenBothAreDue()
        {
            // Part 1: When both timers are due at the same interval, restart is prioritized and keep-alive is skipped
            var webSocket1 = new FakeUserDataWebSocket();
            var restClient1 = new FakeRestApiClient();
            var algorithm1 = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);
            var restarted1 = new ManualResetEventSlim(false);
            var createCalls1 = 0;

            using (var brokerage1 = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm1,
                Market.BinanceUS,
                webSocket1,
                restClient1)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(60),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(60)
            })
            {
                restClient1.OnCreateListenKey = () =>
                {
                    var call = Interlocked.Increment(ref createCalls1);
                    if (call >= 2)
                    {
                        brokerage1.ReconnectInterval = TimeSpan.FromHours(23.5);
                        brokerage1.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                        restarted1.Set();
                    }
                    return $"key-{call}";
                };

                brokerage1.GetCashBalance();
                Assert.IsTrue(restarted1.Wait(WaitTimeout), "Scheduled restart did not execute when both timers were due.");
                Assert.AreEqual(0, restClient1.SessionKeepAliveCalls,
                    "Keep-alive must be skipped when restart is due at the same time.");
            }

            // Part 2: When reconnect fires while keep-alive is in flight, they serialize with zero overlap
            var webSocket2 = new FakeUserDataWebSocket();
            var restClient2 = new FakeRestApiClient();
            var algorithm2 = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var activeOps = 0;
            var maxConcurrentOps = 0;
            var keepAliveEntered = new ManualResetEventSlim(false);
            var releaseKeepAlive = new ManualResetEventSlim(false);
            var restartDone = new ManualResetEventSlim(false);
            var createCalls2 = 0;

            using var brokerage2 = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm2,
                Market.BinanceUS,
                webSocket2,
                restClient2)
            {
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(30),
                ReconnectInterval = TimeSpan.FromMilliseconds(120)
            };

            restClient2.OnSessionKeepAlive = () =>
            {
                var current = Interlocked.Increment(ref activeOps);
                UpdateMax(ref maxConcurrentOps, current);
                try
                {
                    keepAliveEntered.Set();
                    releaseKeepAlive.Wait(WaitTimeout);
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref activeOps);
                }
            };

            restClient2.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls2);
                if (call == 1)
                {
                    return "key-1";
                }

                var current = Interlocked.Increment(ref activeOps);
                UpdateMax(ref maxConcurrentOps, current);
                try
                {
                    brokerage2.ReconnectInterval = TimeSpan.FromHours(23.5);
                    brokerage2.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                    return $"key-{call}";
                }
                finally
                {
                    Interlocked.Decrement(ref activeOps);
                    restartDone.Set();
                }
            };

            brokerage2.GetCashBalance();
            Assert.IsTrue(keepAliveEntered.Wait(WaitTimeout), "Keep-alive did not start.");
            // Wait long enough for the 120ms reconnect timer to fire while keep-alive is still blocked
            Thread.Sleep(180);
            Assert.AreEqual(1, Volatile.Read(ref createCalls2), "Restart must not overlap an in-flight keep-alive.");

            releaseKeepAlive.Set();
            Assert.IsTrue(restartDone.Wait(WaitTimeout), "Queued restart did not run after keep-alive finished.");
            Assert.AreEqual(1, Volatile.Read(ref maxConcurrentOps), "Keep-alive and restart must never overlap.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExplicitDisconnectOrDisposeWhileClosedInvalidatesQueuedRetriesWithoutResurrection(bool useDispose)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var createCalls = 0;
            var disconnectedEvent = new ManualResetEventSlim(false);
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }
                throw new InvalidOperationException("outage");
            };

            var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(40),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(200),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(200)
            };

            try
            {
                brokerage.Message += (_, e) =>
                {
                    if (e.Type == BrokerageMessageType.Disconnect)
                    {
                        disconnectedEvent.Set();
                    }
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(disconnectedEvent.Wait(WaitTimeout), "Expected Disconnect on first restart failure.");
                WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromMilliseconds(200),
                    "Backoff retry timer was not armed.");

                // Socket is already closed when explicit Disconnect/Dispose runs
                Assert.IsFalse(webSocket.IsOpen);
                var callsAtShutdown = Volatile.Read(ref createCalls);
                var closeCountBeforeShutdown = webSocket.CloseCount;

                if (useDispose)
                {
                    brokerage.Dispose();
                }
                else
                {
                    brokerage.Disconnect();
                }

                Assert.IsNull(brokerage.CurrentReconnectTimerInterval);
                Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval);
                Assert.Greater(webSocket.CloseCount, closeCountBeforeShutdown,
                    "Explicit shutdown must close pending wrapper attempts even when WebSocket.IsOpen is false.");

                // Wait well past the 200ms retry delay to ensure no retry resurrects the connection
                Thread.Sleep(350);
                Assert.AreEqual(callsAtShutdown, Volatile.Read(ref createCalls),
                    "Queued retries must not run after Disconnect/Dispose.");
                Assert.IsFalse(webSocket.IsOpen, "WebSocket must not resurrect after Disconnect/Dispose.");
            }
            finally
            {
                brokerage.Dispose();
            }
        }

        [Test]
        public void ShutdownDuringInFlightRestartPreventsSocketResurrection()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var createCalls = 0;
            var secondCreateEntered = new ManualResetEventSlim(false);
            var releaseSecondCreate = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }
                secondCreateEntered.Set();
                releaseSecondCreate.Wait(WaitTimeout);
                return "key-2";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(40),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan
            };

            brokerage.GetCashBalance();
            Assert.IsTrue(secondCreateEntered.Wait(WaitTimeout), "Restart did not enter CreateListenKey.");

            // Explicitly disconnect while CreateListenKey is in flight
            brokerage.Disconnect();
            releaseSecondCreate.Set();

            Thread.Sleep(150);
            Assert.IsFalse(webSocket.IsOpen, "Socket must not open after Disconnect during in-flight restart.");
            Assert.IsNull(brokerage.CurrentReconnectTimerInterval);
            Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval);
        }

        [Test]
        public void SecondOutageEmitsSecondDisconnectReconnectPair()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var createCalls = 0;
            var reconnectCount = 0;
            var secondRecovery = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                // Fail once on outage #1 (call 2) and once on outage #2 (call 4)
                if (call == 2 || call == 4)
                {
                    throw new InvalidOperationException($"outage at call {call}");
                }
                return $"key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(50),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(20),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(40)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Reconnect && Interlocked.Increment(ref reconnectCount) == 2)
                {
                    brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                    secondRecovery.Set();
                }
            };

            brokerage.GetCashBalance();
            Assert.IsTrue(secondRecovery.Wait(WaitTimeout), "Second outage recovery did not complete.");

            var types = messages.Select(m => m.Type).ToList();
            Assert.AreEqual(
                new[]
                {
                    BrokerageMessageType.Disconnect,
                    BrokerageMessageType.Reconnect,
                    BrokerageMessageType.Disconnect,
                    BrokerageMessageType.Reconnect
                },
                types);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LazyStartupExceptionsArePreservedWithoutArmingTimersOrRetrying(bool failInCreateListenKey)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            if (failInCreateListenKey)
            {
                restClient.OnCreateListenKey = () => throw new InvalidOperationException("startup listen-key failed");
            }
            else
            {
                webSocket.OnConnect = () => throw new InvalidOperationException("startup connect failed");
            }

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(30),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(30),
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(15)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) => messages.Enqueue(e);

            var ex = Assert.Throws<InvalidOperationException>(() => brokerage.GetCashBalance());
            Assert.IsTrue(ex.Message.Contains(failInCreateListenKey ? "startup listen-key failed" : "startup connect failed", StringComparison.Ordinal));

            Assert.IsNull(brokerage.CurrentReconnectTimerInterval);
            Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval);
            Assert.AreEqual(0, messages.Count);

            var createCountAfterFailure = restClient.CreateListenKeyCalls;
            var connectCountAfterFailure = webSocket.ConnectCount;
            Thread.Sleep(150);

            Assert.AreEqual(createCountAfterFailure, restClient.CreateListenKeyCalls, "Failed lazy startup must not retry.");
            Assert.AreEqual(connectCountAfterFailure, webSocket.ConnectCount, "Failed lazy startup must not retry.");
        }

        [Test]
        public void RealWebSocketClientWrapperRecoversAfterStalledHandshakeTimeoutAndDeliversFill()
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "125.50", "0.75");
            var connectedPaths = new ConcurrentQueue<string>();
            using var serverCts = new CancellationTokenSource();
            using var stalledRequestArrived = new ManualResetEventSlim(false);
            var releaseStalledHandshake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    connectedPaths.Enqueue(path);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (path.EndsWith("/key-2", StringComparison.Ordinal))
                            {
                                stalledRequestArrived.Set();
                                // Withhold HTTP 101 upgrade response to trigger ConnectSync() timeout on daily restart
                                await releaseStalledHandshake.Task.ConfigureAwait(false);
                                if (serverCts.IsCancellationRequested)
                                {
                                    context.Response.Abort();
                                    return;
                                }
                                var stalledWs = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                stalledWs.Dispose();
                                return;
                            }

                            var wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                            using var ws = wsContext.WebSocket;
                            if (path.EndsWith("/key-3", StringComparison.Ordinal))
                            {
                                var bytes = Encoding.UTF8.GetBytes(fillPayload);
                                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);
                            }

                            var buffer = new byte[1024];
                            while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                            {
                                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                if (result.MessageType == WebSocketMessageType.Close)
                                {
                                    break;
                                }
                            }
                        }
                        catch
                        {
                            // expected when stalled handshake is aborted or server stops
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            restClient.OnCreateListenKey = () => $"key-{Interlocked.Increment(ref createCalls)}";

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            using var disconnectedEvent = new ManualResetEventSlim(false);
            using var recoveredEvent = new ManualResetEventSlim(false);
            using var fillReceivedEvent = new ManualResetEventSlim(false);
            var fills = new ConcurrentQueue<OrderEvent>();
            var messages = new ConcurrentQueue<BrokerageMessageEvent>();

            try
            {
                var realWebSocket = new WebSocketClientWrapper();
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    realWebSocket,
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromMilliseconds(80),
                    StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                    ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(30),
                    ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(80)
                };

                var connectionTimeoutProp = typeof(BaseWebsocketsBrokerage)
                    .GetProperty("ConnectionTimeout", BindingFlags.Instance | BindingFlags.NonPublic);
                connectionTimeoutProp.SetValue(brokerage, 250);

                var openField = typeof(WebSocketClientWrapper).GetField("Open", BindingFlags.Instance | BindingFlags.NonPublic);
                var baselineOpenSubscribers = ((EventHandler)openField.GetValue(realWebSocket))?.GetInvocationList().Length ?? 0;

                brokerage.Message += (_, e) =>
                {
                    messages.Enqueue(e);
                    if (e.Type == BrokerageMessageType.Disconnect)
                    {
                        disconnectedEvent.Set();
                    }
                    else if (e.Type == BrokerageMessageType.Reconnect)
                    {
                        brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                        recoveredEvent.Set();
                    }
                };
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceivedEvent.Set();
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(brokerage.IsConnected);

                Assert.IsTrue(stalledRequestArrived.Wait(WaitTimeout), "Daily restart did not reach the stalled handshake.");

                // Outage reporting, retry, recovery, and fill delivery must all complete while key-2 is still withheld
                Assert.IsTrue(disconnectedEvent.Wait(WaitTimeout), "Disconnect was not emitted after stalled handshake timed out.");
                Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Brokerage did not retry and recover while stalled handshake remained withheld.");
                Assert.IsTrue(fillReceivedEvent.Wait(WaitTimeout), "Fill was not received after timeout recovery.");
                WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                    "Normal reconnect interval was not restored after timeout recovery.");

                Assert.IsTrue(brokerage.IsConnected);
                Assert.AreEqual(3, Volatile.Read(ref createCalls));
                Assert.IsTrue(connectedPaths.Any(p => p.EndsWith("/key-1", StringComparison.Ordinal)));
                Assert.IsTrue(connectedPaths.Any(p => p.EndsWith("/key-2", StringComparison.Ordinal)));
                Assert.IsTrue(connectedPaths.Any(p => p.EndsWith("/key-3", StringComparison.Ordinal)));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
                Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Error));
                Assert.AreEqual(baselineOpenSubscribers, ((EventHandler)openField.GetValue(realWebSocket))?.GetInvocationList().Length ?? 0,
                    "WebSocket.Open handlers grew across timeout recovery.");

                var fillList = fills.ToList();
                Assert.AreEqual(1, fillList.Count);
                Assert.AreEqual(OrderStatus.Filled, fillList[0].Status);
                Assert.AreEqual(125.50m, fillList[0].FillPrice);
                Assert.AreEqual(0.75m, fillList[0].FillQuantity);

                // Releasing the withheld handshake after recovery must not disturb the recovered socket
                releaseStalledHandshake.TrySetResult(true);
                Thread.Sleep(200);
                Assert.IsTrue(brokerage.IsConnected);
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
            }
            finally
            {
                serverCts.Cancel();
                releaseStalledHandshake.TrySetResult(true);
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [Test]
        public void QueuedBackoffRetryDoesNotCloseReplacementSocketAfterExplicitConnect()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var createCalls = 0;
            using var disconnectedEvent = new ManualResetEventSlim(false);
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 2)
                {
                    throw new InvalidOperationException("outage on daily restart");
                }
                return $"key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(40),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(40),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(40)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Disconnect)
                {
                    disconnectedEvent.Set();
                }
            };

            brokerage.GetCashBalance();
            Assert.IsTrue(disconnectedEvent.Wait(WaitTimeout), "Expected Disconnect on first restart failure.");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromMilliseconds(40),
                "Backoff retry timer was not armed.");

            var executionLockField = typeof(BinanceBrokerage).GetField("_userStreamExecutionLock", BindingFlags.Instance | BindingFlags.NonPublic);
            var workerRunningField = typeof(BinanceBrokerage).GetField("_workerRunning", BindingFlags.Instance | BindingFlags.NonPublic);
            var pendingRestartField = typeof(BinanceBrokerage).GetField("_pendingRestart", BindingFlags.Instance | BindingFlags.NonPublic);
            var stateLockField = typeof(BinanceBrokerage).GetField("_userStreamStateLock", BindingFlags.Instance | BindingFlags.NonPublic);
            var executionLock = executionLockField.GetValue(brokerage);
            var stateLock = stateLockField.GetValue(brokerage);

            int closeCountAfterExplicitConnect;
            int createCallsAfterExplicitConnect;

            Monitor.Enter(executionLock);
            try
            {
                // Hold the execution lock until the backoff retry worker dequeues _pendingRestart and blocks on _userStreamExecutionLock
                WaitUntil(() =>
                {
                    lock (stateLock)
                    {
                        return (bool)workerRunningField.GetValue(brokerage) && !(bool)pendingRestartField.GetValue(brokerage);
                    }
                }, "Backoff retry worker did not dequeue while waiting for execution lock.");

                brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                brokerage.Connect();

                Assert.IsTrue(brokerage.IsConnected);
                Assert.AreEqual(TimeSpan.FromHours(23.5), brokerage.CurrentReconnectTimerInterval);
                closeCountAfterExplicitConnect = webSocket.CloseCount;
                createCallsAfterExplicitConnect = Volatile.Read(ref createCalls);
            }
            finally
            {
                Monitor.Exit(executionLock);
            }

            // Wait for the superseded worker to wake up, recheck generation, and exit
            WaitUntil(() =>
            {
                lock (stateLock)
                {
                    return !(bool)workerRunningField.GetValue(brokerage);
                }
            }, "Superseded worker did not exit.");

            Assert.IsTrue(webSocket.IsOpen, "Superseded backoff retry must not close the replacement socket.");
            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual(closeCountAfterExplicitConnect, webSocket.CloseCount, "Superseded retry called WebSocket.Close().");
            Assert.AreEqual(createCallsAfterExplicitConnect, Volatile.Read(ref createCalls));
            Assert.AreEqual(TimeSpan.FromHours(23.5), brokerage.CurrentReconnectTimerInterval);
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
        }

        [Test]
        public void QueuedKeepAliveDoesNotExecuteAfterGenerationIsSuperseded()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = Timeout.InfiniteTimeSpan,
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(40)
            };

            brokerage.GetCashBalance();

            var executionLockField = typeof(BinanceBrokerage).GetField("_userStreamExecutionLock", BindingFlags.Instance | BindingFlags.NonPublic);
            var workerRunningField = typeof(BinanceBrokerage).GetField("_workerRunning", BindingFlags.Instance | BindingFlags.NonPublic);
            var pendingKeepAliveField = typeof(BinanceBrokerage).GetField("_pendingKeepAlive", BindingFlags.Instance | BindingFlags.NonPublic);
            var stateLockField = typeof(BinanceBrokerage).GetField("_userStreamStateLock", BindingFlags.Instance | BindingFlags.NonPublic);
            var executionLock = executionLockField.GetValue(brokerage);
            var stateLock = stateLockField.GetValue(brokerage);

            Monitor.Enter(executionLock);
            try
            {
                WaitUntil(() =>
                {
                    lock (stateLock)
                    {
                        return (bool)workerRunningField.GetValue(brokerage) && !(bool)pendingKeepAliveField.GetValue(brokerage);
                    }
                }, "Keep-alive worker did not dequeue while waiting for execution lock.");

                brokerage.StandardKeepAliveInterval = TimeSpan.FromMinutes(30);
                brokerage.Disconnect();
                brokerage.Connect();
            }
            finally
            {
                Monitor.Exit(executionLock);
            }

            WaitUntil(() =>
            {
                lock (stateLock)
                {
                    return !(bool)workerRunningField.GetValue(brokerage);
                }
            }, "Superseded keep-alive worker did not exit.");

            Assert.IsTrue(webSocket.IsOpen);
            Assert.AreEqual(0, restClient.SessionKeepAliveCalls, "Superseded keep-alive must not run after generation expires.");
            Assert.AreEqual(TimeSpan.FromMinutes(30), brokerage.CurrentKeepAliveTimerInterval);
        }

        [Test]
        public void FailedExplicitConnectDuringActiveOutagePreservesRecoveryBackoff()
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);

            var createCalls = 0;
            using var disconnectedEvent = new ManualResetEventSlim(false);
            using var recoveredEvent = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 2)
                {
                    throw new InvalidOperationException("daily restart failed");
                }
                if (call == 3)
                {
                    throw new InvalidOperationException("explicit connect failed during backoff");
                }
                return $"key-{call}";
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(40),
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(300),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(600)
            };

            var messages = new ConcurrentQueue<BrokerageMessageEvent>();
            brokerage.Message += (_, e) =>
            {
                messages.Enqueue(e);
                if (e.Type == BrokerageMessageType.Disconnect)
                {
                    disconnectedEvent.Set();
                }
                else if (e.Type == BrokerageMessageType.Reconnect)
                {
                    brokerage.ReconnectInterval = TimeSpan.FromHours(23.5);
                    recoveredEvent.Set();
                }
            };

            brokerage.GetCashBalance();
            Assert.IsTrue(disconnectedEvent.Wait(WaitTimeout), "Expected Disconnect on daily restart failure.");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromMilliseconds(300),
                "Initial backoff retry timer was not armed.");

            // Explicit Connect() fails during the active outage backoff window
            var ex = Assert.Throws<InvalidOperationException>(() => brokerage.Connect());
            Assert.IsTrue(ex.Message.Contains("explicit connect failed during backoff", StringComparison.Ordinal));
            Assert.IsNotNull(brokerage.CurrentReconnectTimerInterval,
                "Failed explicit Connect() during active outage must preserve backoff retry timer.");

            // Automatic backoff recovery must still proceed with key #4 and recover
            Assert.IsTrue(recoveredEvent.Wait(WaitTimeout), "Recovery did not complete after failed explicit Connect().");
            WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                "Normal reconnect interval was not restored after recovery.");

            Assert.IsTrue(brokerage.IsConnected);
            Assert.AreEqual(4, Volatile.Read(ref createCalls));
            Assert.AreEqual($"{BinanceUSWsUrl}/key-4", webSocket.InitializedUrls.Last());
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
            Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
            Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Error));

            var fills = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) => fills.AddRange(events);
            webSocket.EmitTextMessage(BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "101.00", "0.25"));
            Assert.AreEqual(1, fills.Count);
            Assert.AreEqual(OrderStatus.Filled, fills[0].Status);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FailedExplicitConnectAfterDisconnectDoesNotStartRetries(bool disconnectDuringOutage)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            var createCalls = 0;
            using var disconnectedEvent = new ManualResetEventSlim(false);
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }
                throw new InvalidOperationException($"connect error #{call}");
            };

            using var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = disconnectDuringOutage ? TimeSpan.FromMilliseconds(40) : Timeout.InfiniteTimeSpan,
                StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(30),
                ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(60)
            };

            brokerage.Message += (_, e) =>
            {
                if (e.Type == BrokerageMessageType.Disconnect)
                {
                    disconnectedEvent.Set();
                }
            };

            brokerage.GetCashBalance();

            if (disconnectDuringOutage)
            {
                Assert.IsTrue(disconnectedEvent.Wait(WaitTimeout), "Expected outage Disconnect before explicit Disconnect().");
                WaitUntil(() => brokerage.CurrentReconnectTimerInterval != null, "Backoff timer was not armed.");
            }

            brokerage.Disconnect();
            Assert.IsNull(brokerage.CurrentReconnectTimerInterval);

            Assert.Throws<InvalidOperationException>(() => brokerage.Connect());
            Assert.IsNull(brokerage.CurrentReconnectTimerInterval,
                "Failed explicit Connect() after Disconnect() must not arm background retries.");
            Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval);

            var callsAfterFailedConnect = Volatile.Read(ref createCalls);
            Thread.Sleep(150);

            Assert.AreEqual(callsAfterFailedConnect, Volatile.Read(ref createCalls),
                "Background retries must not run after explicit Disconnect().");
            Assert.IsFalse(webSocket.IsOpen);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DisconnectOrDisposeDuringLazyStartupPreventsOpeningSocketAndArmingTimers(bool useDispose)
        {
            var webSocket = new FakeUserDataWebSocket();
            var restClient = new FakeRestApiClient();
            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out _, out _);

            using var createEntered = new ManualResetEventSlim(false);
            using var releaseCreate = new ManualResetEventSlim(false);

            restClient.OnCreateListenKey = () =>
            {
                createEntered.Set();
                releaseCreate.Wait(WaitTimeout);
                return "key-startup";
            };

            var brokerage = new TestBinanceBrokerage(
                BinanceUSWsUrl,
                BinanceUSWsUrl,
                algorithm,
                Market.BinanceUS,
                webSocket,
                restClient)
            {
                ReconnectInterval = TimeSpan.FromMilliseconds(30),
                StandardKeepAliveInterval = TimeSpan.FromMilliseconds(30)
            };

            try
            {
                var startupTask = Task.Run(() => brokerage.GetCashBalance());
                Assert.IsTrue(createEntered.Wait(WaitTimeout), "Lazy startup did not enter CreateListenKey().");

                if (useDispose)
                {
                    brokerage.Dispose();
                }
                else
                {
                    brokerage.Disconnect();
                }

                releaseCreate.Set();

                if (useDispose)
                {
                    var agg = Assert.Throws<AggregateException>(() => startupTask.Wait(WaitTimeout));
                    Assert.IsInstanceOf<ObjectDisposedException>(agg.InnerException);
                }
                else
                {
                    Assert.IsTrue(startupTask.Wait(WaitTimeout), "GetCashBalance() did not finish after Disconnect().");
                }

                Assert.AreEqual(0, webSocket.ConnectCount, "Shutdown during lazy startup must prevent opening the socket.");
                Assert.IsFalse(webSocket.IsOpen, "Socket must remain closed after shutdown during lazy startup.");
                Assert.IsNull(brokerage.CurrentReconnectTimerInterval, "Reconnect timer must not be armed after shutdown during lazy startup.");
                Assert.IsNull(brokerage.CurrentKeepAliveTimerInterval, "Keep-alive timer must not be armed after shutdown during lazy startup.");

                Thread.Sleep(150);
                Assert.AreEqual(0, webSocket.ConnectCount);
                Assert.IsFalse(webSocket.IsOpen);
            }
            finally
            {
                releaseCreate.Set();
                brokerage.Dispose();
            }
        }

        [Test]
        public void FailedExplicitConnectInCreateListenKeyPreservesWrapperAutoReconnectAndDeliversFill()
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "130.25", "0.6");
            using var serverCts = new CancellationTokenSource();
            var key1RequestCount = 0;
            var releaseFirstClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var secondUpgradeArrived = new ManualResetEventSlim(false);
            var releaseSecondUpgrade = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    var attempt = path.EndsWith("/key-1", StringComparison.Ordinal)
                        ? Interlocked.Increment(ref key1RequestCount)
                        : 0;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (attempt == 1)
                            {
                                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                using (ws)
                                {
                                    await releaseFirstClose.Task.ConfigureAwait(false);
                                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "peer drop", serverCts.Token).ConfigureAwait(false);
                                }
                                return;
                            }

                            if (attempt == 2)
                            {
                                secondUpgradeArrived.Set();
                                // Hold the wrapper's automatic second upgrade for key-1 while explicit Connect() runs and fails
                                await releaseSecondUpgrade.Task.ConfigureAwait(false);
                                if (serverCts.IsCancellationRequested)
                                {
                                    context.Response.Abort();
                                    return;
                                }
                                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                using (ws)
                                {
                                    var bytes = Encoding.UTF8.GetBytes(fillPayload);
                                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);

                                    var buffer = new byte[1024];
                                    while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                                    {
                                        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                        if (result.MessageType == WebSocketMessageType.Close)
                                        {
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // expected on shutdown
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            var stopSessionCalls = 0;
            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }
                throw new InvalidOperationException("simulated CreateListenKey failure on explicit Connect()");
            };
            restClient.OnStopSession = () => Interlocked.Increment(ref stopSessionCalls);

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            using var fillReceived = new ManualResetEventSlim(false);
            var fills = new ConcurrentQueue<OrderEvent>();
            var messages = new ConcurrentQueue<BrokerageMessageEvent>();

            try
            {
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    new WebSocketClientWrapper(),
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromHours(23.5),
                    StandardKeepAliveInterval = TimeSpan.FromMinutes(30)
                };

                brokerage.Message += (_, e) => messages.Enqueue(e);
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceived.Set();
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(brokerage.IsConnected);

                // Trigger a peer-initiated normal close and wait until the wrapper starts its automatic reconnect for key-1
                releaseFirstClose.TrySetResult(true);
                Assert.IsTrue(secondUpgradeArrived.Wait(WaitTimeout), "Wrapper did not start automatic reconnect upgrade for key-1.");
                WaitUntil(() => !brokerage.IsConnected, "Brokerage remained connected after peer close.");

                // Explicit Connect() fails in CreateListenKey() before starting a replacement socket
                var ex = Assert.Throws<InvalidOperationException>(() => brokerage.Connect());
                Assert.IsTrue(ex.Message.Contains("simulated CreateListenKey failure", StringComparison.Ordinal));

                Assert.IsNotNull(brokerage.CurrentReconnectTimerInterval,
                    "Daily reconnect timer must remain enabled when explicit Connect() fails before touching the socket.");
                Assert.IsNotNull(brokerage.CurrentKeepAliveTimerInterval,
                    "Keep-alive timer must remain enabled when explicit Connect() fails before touching the socket.");
                Assert.AreEqual(0, Volatile.Read(ref stopSessionCalls),
                    "Failed CreateListenKey() must not close the wrapper or stop the active listen-key session.");
                Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));

                // Accept the held upgrade for key-1 and deliver a fill on the reopened socket
                releaseSecondUpgrade.TrySetResult(true);
                WaitUntil(() => brokerage.IsConnected, "Wrapper's automatic reconnect for key-1 did not reopen.");
                Assert.IsTrue(fillReceived.Wait(WaitTimeout), "Fill was not received after automatic reconnect reopened.");

                Assert.IsNotNull(brokerage.CurrentReconnectTimerInterval);
                var fillList = fills.ToList();
                Assert.AreEqual(1, fillList.Count);
                Assert.AreEqual(OrderStatus.Filled, fillList[0].Status);
                Assert.AreEqual(130.25m, fillList[0].FillPrice);
                Assert.AreEqual(0.6m, fillList[0].FillQuantity);
            }
            finally
            {
                serverCts.Cancel();
                releaseFirstClose.TrySetResult(true);
                releaseSecondUpgrade.TrySetResult(true);
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [Test]
        public void FailedExplicitConnectAfterDisruptingActiveStreamEmitsDisconnectAndRecoversWithRealWrapper()
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "140.00", "0.8");
            using var serverCts = new CancellationTokenSource();
            var key1RequestCount = 0;
            var releaseFirstClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var key1SecondUpgradeArrived = new ManualResetEventSlim(false);
            var releaseStalledUpgrades = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    var key1Attempt = path.EndsWith("/key-1", StringComparison.Ordinal)
                        ? Interlocked.Increment(ref key1RequestCount)
                        : 0;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (key1Attempt == 1)
                            {
                                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                using (ws)
                                {
                                    await releaseFirstClose.Task.ConfigureAwait(false);
                                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "peer drop", serverCts.Token).ConfigureAwait(false);
                                }
                                return;
                            }

                            if (key1Attempt == 2)
                            {
                                key1SecondUpgradeArrived.Set();
                                await releaseStalledUpgrades.Task.ConfigureAwait(false);
                                if (serverCts.IsCancellationRequested)
                                {
                                    context.Response.Abort();
                                    return;
                                }
                                var stalledWs = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                stalledWs.Dispose();
                                return;
                            }

                            if (path.EndsWith("/key-2", StringComparison.Ordinal))
                            {
                                // Stall explicit Connect()'s key-2 handshake so ConnectSync() times out
                                await releaseStalledUpgrades.Task.ConfigureAwait(false);
                                if (serverCts.IsCancellationRequested)
                                {
                                    context.Response.Abort();
                                    return;
                                }
                                var stalledWs = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                stalledWs.Dispose();
                                return;
                            }

                            var recoveredWs = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                            using (recoveredWs)
                            {
                                if (path.EndsWith("/key-3", StringComparison.Ordinal))
                                {
                                    var bytes = Encoding.UTF8.GetBytes(fillPayload);
                                    await recoveredWs.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);
                                }

                                var buffer = new byte[1024];
                                while (recoveredWs.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                                {
                                    var result = await recoveredWs.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                    if (result.MessageType == WebSocketMessageType.Close)
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // expected when stalled handshakes abort or server shuts down
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            restClient.OnCreateListenKey = () => $"key-{Interlocked.Increment(ref createCalls)}";

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            using var disconnectedEvent = new ManualResetEventSlim(false);
            using var reconnectedEvent = new ManualResetEventSlim(false);
            using var fillReceived = new ManualResetEventSlim(false);
            var fills = new ConcurrentQueue<OrderEvent>();
            var messages = new ConcurrentQueue<BrokerageMessageEvent>();

            try
            {
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    new WebSocketClientWrapper(),
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromHours(23.5),
                    StandardKeepAliveInterval = Timeout.InfiniteTimeSpan,
                    ReconnectRetryInitialDelay = TimeSpan.FromMilliseconds(40),
                    ReconnectRetryMaxDelay = TimeSpan.FromMilliseconds(80)
                };

                var connectionTimeoutProp = typeof(BaseWebsocketsBrokerage)
                    .GetProperty("ConnectionTimeout", BindingFlags.Instance | BindingFlags.NonPublic);
                connectionTimeoutProp.SetValue(brokerage, 250);

                brokerage.Message += (_, e) =>
                {
                    messages.Enqueue(e);
                    if (e.Type == BrokerageMessageType.Disconnect)
                    {
                        disconnectedEvent.Set();
                    }
                    else if (e.Type == BrokerageMessageType.Reconnect)
                    {
                        reconnectedEvent.Set();
                    }
                };
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceived.Set();
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(brokerage.IsConnected);

                releaseFirstClose.TrySetResult(true);
                Assert.IsTrue(key1SecondUpgradeArrived.Wait(WaitTimeout));
                WaitUntil(() => !brokerage.IsConnected, "Brokerage remained connected after peer close.");

                // Explicit Connect() gets key-2, closes the pending key-1 reconnect, then times out on key-2
                Assert.Throws<TimeoutException>(() => brokerage.Connect());

                // Outage must be reported and automatic backoff retry must recover on key-3 and deliver the fill
                Assert.IsTrue(disconnectedEvent.Wait(WaitTimeout), "Expected Disconnect after explicit Connect() disrupted active stream and failed.");
                Assert.IsTrue(reconnectedEvent.Wait(WaitTimeout), "Backoff retry did not recover on key-3.");
                Assert.IsTrue(fillReceived.Wait(WaitTimeout), "Fill was not received after recovery on key-3.");
                WaitUntil(() => brokerage.CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5),
                    "Daily reconnect interval was not restored after recovery.");

                Assert.IsTrue(brokerage.IsConnected);
                Assert.AreEqual(3, Volatile.Read(ref createCalls));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(1, messages.Count(m => m.Type == BrokerageMessageType.Reconnect));
                Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Error));

                var fillList = fills.ToList();
                Assert.AreEqual(1, fillList.Count);
                Assert.AreEqual(OrderStatus.Filled, fillList[0].Status);
                Assert.AreEqual(140m, fillList[0].FillPrice);
                Assert.AreEqual(0.8m, fillList[0].FillQuantity);
            }
            finally
            {
                serverCts.Cancel();
                releaseFirstClose.TrySetResult(true);
                releaseStalledUpgrades.TrySetResult(true);
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [Test]
        public void ExplicitConnectAfterPeerDropReplacesPendingReconnectWithoutStoppingNewSession()
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "145.50", "0.3");
            using var serverCts = new CancellationTokenSource();
            var key1RequestCount = 0;
            var releaseFirstClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var key1SecondUpgradeArrived = new ManualResetEventSlim(false);
            var releaseStalledKey1Upgrade = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    var key1Attempt = path.EndsWith("/key-1", StringComparison.Ordinal)
                        ? Interlocked.Increment(ref key1RequestCount)
                        : 0;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (key1Attempt == 1)
                            {
                                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                using (ws)
                                {
                                    await releaseFirstClose.Task.ConfigureAwait(false);
                                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "peer drop", serverCts.Token).ConfigureAwait(false);
                                }
                                return;
                            }

                            if (key1Attempt == 2)
                            {
                                key1SecondUpgradeArrived.Set();
                                await releaseStalledKey1Upgrade.Task.ConfigureAwait(false);
                                if (serverCts.IsCancellationRequested)
                                {
                                    context.Response.Abort();
                                    return;
                                }
                                var stalledWs = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                stalledWs.Dispose();
                                return;
                            }

                            var replacementWs = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                            using (replacementWs)
                            {
                                if (path.EndsWith("/key-2", StringComparison.Ordinal))
                                {
                                    var bytes = Encoding.UTF8.GetBytes(fillPayload);
                                    await replacementWs.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);
                                }

                                var buffer = new byte[1024];
                                while (replacementWs.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                                {
                                    var result = await replacementWs.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                    if (result.MessageType == WebSocketMessageType.Close)
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // expected on shutdown
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            restClient.OnCreateListenKey = () => $"key-{Interlocked.Increment(ref createCalls)}";

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            using var fillReceived = new ManualResetEventSlim(false);
            var fills = new ConcurrentQueue<OrderEvent>();

            try
            {
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    new WebSocketClientWrapper(),
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromHours(23.5),
                    StandardKeepAliveInterval = TimeSpan.FromMinutes(30)
                };

                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceived.Set();
                };

                brokerage.GetCashBalance();
                Assert.IsTrue(brokerage.IsConnected);

                releaseFirstClose.TrySetResult(true);
                Assert.IsTrue(key1SecondUpgradeArrived.Wait(WaitTimeout));
                WaitUntil(() => !brokerage.IsConnected, "Brokerage remained connected after peer close.");

                // Explicit Connect() replaces the stalled key-1 reconnect with key-2 without stopping key-2's REST session
                brokerage.Connect();
                Assert.IsTrue(brokerage.IsConnected);
                Assert.IsTrue(fillReceived.Wait(WaitTimeout), "Fill was not received on key-2.");
                Assert.AreEqual(0, restClient.StopSessionCalls, "Replacing key-1 after CreateListenKey(key-2) must not call StopSession() on key-2.");
                Assert.AreEqual(TimeSpan.FromHours(23.5), brokerage.CurrentReconnectTimerInterval);
                Assert.AreEqual(TimeSpan.FromMinutes(30), brokerage.CurrentKeepAliveTimerInterval);

                var fillList = fills.ToList();
                Assert.AreEqual(1, fillList.Count);
                Assert.AreEqual(OrderStatus.Filled, fillList[0].Status);
                Assert.AreEqual(145.50m, fillList[0].FillPrice);
                Assert.AreEqual(0.3m, fillList[0].FillQuantity);
            }
            finally
            {
                serverCts.Cancel();
                releaseFirstClose.TrySetResult(true);
                releaseStalledKey1Upgrade.TrySetResult(true);
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FailedExplicitConnectAfterWrapperReopensPreservesOriginalKeepAliveDeadline(bool reopenAfterDeadline)
        {
            var tcpListener = new TcpListener(IPAddress.Loopback, 0);
            tcpListener.Start();
            var port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
            tcpListener.Stop();

            using var server = new HttpListener();
            server.Prefixes.Add($"http://127.0.0.1:{port}/");
            server.Start();

            var algorithm = CreateAlgorithm(AccountType.Cash, Market.BinanceUS, out var order, out _);
            var fillPayload = BuildSpotFillJson(order.BrokerId[0], "BTCUSDT", "150.00", "0.4");
            using var serverCts = new CancellationTokenSource();
            var key1RequestCount = 0;
            var releaseFirstClose = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var secondUpgradeArrived = new ManualResetEventSlim(false);
            var releaseSecondUpgrade = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await server.GetContextAsync().ConfigureAwait(false);
                    }
                    catch (HttpListenerException)
                    {
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }

                    var path = context.Request.Url.AbsolutePath;
                    var attempt = path.EndsWith("/key-1", StringComparison.Ordinal)
                        ? Interlocked.Increment(ref key1RequestCount)
                        : 0;

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (attempt == 1)
                            {
                                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                using (ws)
                                {
                                    await releaseFirstClose.Task.ConfigureAwait(false);
                                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "peer drop", serverCts.Token).ConfigureAwait(false);
                                }
                                return;
                            }

                            if (attempt == 2)
                            {
                                secondUpgradeArrived.Set();
                                await releaseSecondUpgrade.Task.ConfigureAwait(false);
                                if (serverCts.IsCancellationRequested)
                                {
                                    context.Response.Abort();
                                    return;
                                }

                                var ws = (await context.AcceptWebSocketAsync(null).ConfigureAwait(false)).WebSocket;
                                using (ws)
                                {
                                    var bytes = Encoding.UTF8.GetBytes(fillPayload);
                                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, serverCts.Token).ConfigureAwait(false);

                                    var buffer = new byte[1024];
                                    while (ws.State == WebSocketState.Open && !serverCts.IsCancellationRequested)
                                    {
                                        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), serverCts.Token).ConfigureAwait(false);
                                        if (result.MessageType == WebSocketMessageType.Close)
                                        {
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // expected on shutdown
                        }
                    });
                }
            });

            var restClient = new FakeRestApiClient();
            var createCalls = 0;
            using var createKey2Entered = new ManualResetEventSlim(false);
            using var releaseCreateKey2 = new ManualResetEventSlim(false);
            using var keepAliveRan = new ManualResetEventSlim(false);
            var stopwatch = new Stopwatch();
            long firstKeepAliveElapsedMs = -1;

            restClient.OnCreateListenKey = () =>
            {
                var call = Interlocked.Increment(ref createCalls);
                if (call == 1)
                {
                    return "key-1";
                }

                createKey2Entered.Set();
                releaseCreateKey2.Wait(WaitTimeout);
                throw new InvalidOperationException("simulated CreateListenKey #2 failure");
            };

            restClient.OnSessionKeepAlive = () =>
            {
                if (Interlocked.CompareExchange(ref firstKeepAliveElapsedMs, stopwatch.ElapsedMilliseconds, -1) == -1)
                {
                    keepAliveRan.Set();
                }
                return true;
            };

            var wsBaseUrl = $"ws://127.0.0.1:{port}/ws";
            using var fillReceived = new ManualResetEventSlim(false);
            var fills = new ConcurrentQueue<OrderEvent>();
            var messages = new ConcurrentQueue<BrokerageMessageEvent>();

            try
            {
                // 1 s keep-alive interval models a 2 s scaled listen-key lifetime (30 min ping / 60 min expiry)
                using var brokerage = new TestBinanceBrokerage(
                    wsBaseUrl,
                    wsBaseUrl,
                    algorithm,
                    Market.BinanceUS,
                    new WebSocketClientWrapper(),
                    restClient)
                {
                    ReconnectInterval = TimeSpan.FromHours(23.5),
                    StandardKeepAliveInterval = TimeSpan.FromMilliseconds(1000)
                };

                brokerage.Message += (_, e) => messages.Enqueue(e);
                brokerage.OrdersStatusChanged += (_, events) =>
                {
                    foreach (var orderEvent in events)
                    {
                        fills.Enqueue(orderEvent);
                    }
                    fillReceived.Set();
                };

                brokerage.GetCashBalance();
                stopwatch.Start();
                Assert.IsTrue(brokerage.IsConnected);

                // Peer drops the socket and the wrapper starts an automatic reconnect for key-1
                releaseFirstClose.TrySetResult(true);
                Assert.IsTrue(secondUpgradeArrived.Wait(WaitTimeout), "Wrapper did not start automatic reconnect upgrade for key-1.");
                WaitUntil(() => !brokerage.IsConnected, "Brokerage remained connected after peer close.");

                // Start explicit Connect() before the 1 s deadline and hold CreateListenKey #2
                var connectStartDelayMs = reopenAfterDeadline ? 700 : 250;
                var remainingToConnect = connectStartDelayMs - (int)stopwatch.ElapsedMilliseconds;
                if (remainingToConnect > 0)
                {
                    Thread.Sleep(remainingToConnect);
                }

                Exception connectException = null;
                var connectTask = Task.Run(() =>
                {
                    try
                    {
                        brokerage.Connect();
                    }
                    catch (Exception ex)
                    {
                        connectException = ex;
                    }
                });
                Assert.IsTrue(createKey2Entered.Wait(WaitTimeout), "Explicit Connect() did not enter CreateListenKey #2.");

                // Reopen key-1's automatic upgrade BEFORE CreateListenKey #2 fails
                var reopenTargetMs = reopenAfterDeadline ? 1200 : 550;
                var remainingToReopen = reopenTargetMs - (int)stopwatch.ElapsedMilliseconds;
                if (remainingToReopen > 0)
                {
                    Thread.Sleep(remainingToReopen);
                }

                releaseSecondUpgrade.TrySetResult(true);
                WaitUntil(() => brokerage.IsConnected, "Automatic reconnect for key-1 did not reopen before CreateListenKey #2 failed.");

                // Now fail CreateListenKey #2
                var failElapsedMs = stopwatch.ElapsedMilliseconds;
                releaseCreateKey2.Set();
                Assert.IsTrue(connectTask.Wait(WaitTimeout), "Explicit Connect() did not finish after CreateListenKey #2 failed.");
                Assert.IsInstanceOf<InvalidOperationException>(connectException);

                // Keep-alive must preserve key-1's original 1 s deadline rather than pushing out a full 1 s from WebSocket.Open
                Assert.IsTrue(keepAliveRan.Wait(WaitTimeout), "Keep-alive did not run after failed explicit Connect().");
                var keepAliveAtMs = Volatile.Read(ref firstKeepAliveElapsedMs);
                if (reopenAfterDeadline)
                {
                    Assert.Less(keepAliveAtMs - failElapsedMs, 400,
                        $"Overdue keep-alive should run promptly after CreateListenKey #2 failed (fail at {failElapsedMs} ms, keep-alive at {keepAliveAtMs} ms).");
                    Assert.Less(keepAliveAtMs, 1800,
                        $"Keep-alive slipped past scaled key expiry (ran at {keepAliveAtMs} ms).");
                }
                else
                {
                    Assert.Less(keepAliveAtMs, 1350,
                        $"Keep-alive slipped past original ~1000 ms deadline after early reopen at ~550 ms (ran at {keepAliveAtMs} ms).");
                }

                Assert.IsTrue(fillReceived.Wait(WaitTimeout), "Fill was not delivered on reopened key-1 socket.");
                Assert.AreEqual(0, restClient.StopSessionCalls);
                Assert.AreEqual(0, messages.Count(m => m.Type == BrokerageMessageType.Disconnect));
                Assert.AreEqual(1, fills.Count);
                Assert.AreEqual(OrderStatus.Filled, fills.First().Status);
            }
            finally
            {
                serverCts.Cancel();
                releaseFirstClose.TrySetResult(true);
                releaseSecondUpgrade.TrySetResult(true);
                releaseCreateKey2.Set();
                server.Abort();
                serverTask.Wait(TimeSpan.FromSeconds(2));
            }
        }

        private static IAlgorithm CreateAlgorithm(
            AccountType accountType,
            string market,
            out Order trackedOrder,
            out SecurityTransactionManager transactions,
            SecurityType securityType = SecurityType.Crypto,
            string ticker = "BTCUSDT")
        {
            var securities = new SecurityManager(new TimeKeeper(DateTime.UtcNow, TimeZones.Utc));
            var algorithmSettings = new AlgorithmSettings();
            transactions = new SecurityTransactionManager(null, securities);

            var symbol = Symbol.Create(ticker, securityType, market);
            trackedOrder = new MarketOrder(symbol, 1m, DateTime.UtcNow)
            {
                Status = OrderStatus.Submitted
            };
            trackedOrder.BrokerId.Add("123456789");

            var orderProcessor = new FakeOrderProcessor();
            orderProcessor.AddOrder(trackedOrder);
            transactions.SetOrderProcessor(orderProcessor);

            var brokerageModel = new BinanceBrokerageModel(accountType);
            var algorithm = new Mock<IAlgorithm>();
            algorithm.Setup(a => a.Transactions).Returns(transactions);
            algorithm.Setup(a => a.BrokerageModel).Returns(brokerageModel);
            algorithm.Setup(a => a.Portfolio).Returns(new SecurityPortfolioManager(securities, transactions, algorithmSettings));
            return algorithm.Object;
        }

        private static string BuildSpotFillJson(string orderId, string symbol, string price, string quantity)
        {
            return $@"{{
                ""e"": ""executionReport"",
                ""s"": ""{symbol}"",
                ""S"": ""BUY"",
                ""o"": ""MARKET"",
                ""q"": ""{quantity}"",
                ""p"": ""{price}"",
                ""P"": ""0"",
                ""x"": ""TRADE"",
                ""X"": ""FILLED"",
                ""i"": ""{orderId}"",
                ""l"": ""{quantity}"",
                ""z"": ""{quantity}"",
                ""L"": ""{price}"",
                ""n"": ""0"",
                ""T"": 1700000000000,
                ""t"": 1
            }}";
        }

        private static string BuildFuturesFillJson(string orderId, string symbol, string price, string quantity)
        {
            return $@"{{
                ""e"": ""ORDER_TRADE_UPDATE"",
                ""o"": {{
                    ""s"": ""{symbol}"",
                    ""S"": ""BUY"",
                    ""o"": ""MARKET"",
                    ""q"": ""{quantity}"",
                    ""p"": ""{price}"",
                    ""sp"": ""0"",
                    ""x"": ""TRADE"",
                    ""X"": ""FILLED"",
                    ""i"": ""{orderId}"",
                    ""si"": ""0"",
                    ""l"": ""{quantity}"",
                    ""L"": ""{price}"",
                    ""n"": ""0"",
                    ""T"": 1700000000000,
                    ""t"": 1
                }}
            }}";
        }

        private static void WaitUntil(Func<bool> predicate, string failureMessage)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                {
                    return;
                }
                Thread.Sleep(10);
            }

            Assert.Fail(failureMessage);
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            int initial;
            do
            {
                initial = Volatile.Read(ref target);
                if (candidate <= initial)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref target, candidate, initial) != initial);
        }

        private sealed class TestBinanceBrokerage : BinanceBrokerage
        {
            private readonly IWebSocket _webSocket;
            private readonly BinanceBaseRestApiClient _apiClient;

            public TestBinanceBrokerage(
                string dataWsUrl,
                string orderWsUrl,
                IAlgorithm algorithm,
                string market,
                IWebSocket webSocket,
                BinanceBaseRestApiClient apiClient)
                : base(market)
            {
                _webSocket = webSocket;
                _apiClient = apiClient;
                Initialize(dataWsUrl, orderWsUrl, "https://localhost", "key", "secret", algorithm, new AggregationManager(), null, market);
            }

            internal override IWebSocket CreateUserDataWebSocket() => _webSocket;

            protected override BinanceBaseRestApiClient GetApiClient(ISymbolMapper symbolMapper, ISecurityProvider securityProvider,
                string restApiUrl, string apiKey, string apiSecret, RateGate rateGate) => _apiClient;

            public bool CurrentCrossMarginTimersRestored()
            {
                return CurrentReconnectTimerInterval == TimeSpan.FromHours(23.5)
                    && CurrentKeepAliveTimerInterval == TimeSpan.FromHours(23.5);
            }
        }

        private sealed class TestBinanceUSBrokerage : BinanceUSBrokerage
        {
            private readonly IWebSocket _webSocket;
            private readonly BinanceBaseRestApiClient _apiClient;

            public TestBinanceUSBrokerage(string wsUrl, IAlgorithm algorithm, IWebSocket webSocket, BinanceBaseRestApiClient apiClient)
            {
                _webSocket = webSocket;
                _apiClient = apiClient;
                Initialize(wsUrl, wsUrl, "https://localhost", "key", "secret", algorithm, new AggregationManager(), null, Market.BinanceUS);
            }

            internal override IWebSocket CreateUserDataWebSocket() => _webSocket;

            protected override BinanceBaseRestApiClient GetApiClient(ISymbolMapper symbolMapper, ISecurityProvider securityProvider,
                string restApiUrl, string apiKey, string apiSecret, RateGate rateGate) => _apiClient;
        }

        private sealed class TestBinanceFuturesBrokerage : BinanceFuturesBrokerage
        {
            private readonly IWebSocket _webSocket;
            private readonly BinanceBaseRestApiClient _apiClient;

            public TestBinanceFuturesBrokerage(string wsUrl, IAlgorithm algorithm, IWebSocket webSocket, BinanceBaseRestApiClient apiClient)
            {
                _webSocket = webSocket;
                _apiClient = apiClient;
                Initialize(wsUrl, wsUrl, "https://localhost", "key", "secret", algorithm, new AggregationManager(), null, Market.Binance);
            }

            internal override IWebSocket CreateUserDataWebSocket() => _webSocket;

            protected override BinanceBaseRestApiClient GetApiClient(ISymbolMapper symbolMapper, ISecurityProvider securityProvider,
                string restApiUrl, string apiKey, string apiSecret, RateGate rateGate) => _apiClient;
        }

        private sealed class TestBinanceCoinFuturesBrokerage : BinanceCoinFuturesBrokerage
        {
            private readonly IWebSocket _webSocket;
            private readonly BinanceBaseRestApiClient _apiClient;

            public TestBinanceCoinFuturesBrokerage(string wsUrl, IAlgorithm algorithm, IWebSocket webSocket, BinanceBaseRestApiClient apiClient)
            {
                _webSocket = webSocket;
                _apiClient = apiClient;
                Initialize(wsUrl, wsUrl, "https://localhost", "key", "secret", algorithm, new AggregationManager(), null, Market.Binance);
            }

            internal override IWebSocket CreateUserDataWebSocket() => _webSocket;

            protected override BinanceBaseRestApiClient GetApiClient(ISymbolMapper symbolMapper, ISecurityProvider securityProvider,
                string restApiUrl, string apiKey, string apiSecret, RateGate rateGate) => _apiClient;
        }

        private sealed class FakeRestApiClient : BinanceBaseRestApiClient
        {
            private int _createListenKeyCalls;
            private int _sessionKeepAliveCalls;
            private int _stopSessionCalls;

            public int CreateListenKeyCalls => Volatile.Read(ref _createListenKeyCalls);
            public int SessionKeepAliveCalls => Volatile.Read(ref _sessionKeepAliveCalls);
            public int StopSessionCalls => Volatile.Read(ref _stopSessionCalls);

            public Func<string> OnCreateListenKey { get; set; }
            public Func<bool> OnSessionKeepAlive { get; set; }
            public Action OnStopSession { get; set; }

            public FakeRestApiClient()
                : base(null, null, "key", "secret", "https://localhost", new RateGate(100, TimeSpan.FromSeconds(1)))
            {
            }

            protected override JsonConverter CreateAccountConverter() => null;

            public override BalanceEntry[] GetCashBalance() => Array.Empty<BalanceEntry>();

            public override string CreateListenKey()
            {
                var call = Interlocked.Increment(ref _createListenKeyCalls);
                return OnCreateListenKey != null ? OnCreateListenKey() : $"listen-key-{call}";
            }

            public override bool SessionKeepAlive()
            {
                Interlocked.Increment(ref _sessionKeepAliveCalls);
                return OnSessionKeepAlive == null || OnSessionKeepAlive();
            }

            public override void StopSession()
            {
                Interlocked.Increment(ref _stopSessionCalls);
                OnStopSession?.Invoke();
            }
        }

        private sealed class FakeUserDataWebSocket : IWebSocket
        {
            private EventHandler _open;
            private int _connectCount;
            private int _closeCount;
            private int _closeWhileNotOpenCount;
            private volatile bool _isOpen;

            public ConcurrentQueue<string> InitializedUrls { get; } = new();
            public ConcurrentQueue<string> SentMessages { get; } = new();
            public int ConnectCount => Volatile.Read(ref _connectCount);
            public int CloseCount => Volatile.Read(ref _closeCount);
            public int CloseWhileNotOpenCount => Volatile.Read(ref _closeWhileNotOpenCount);
            public int OpenSubscriberCount => _open?.GetInvocationList().Length ?? 0;
            public bool HasPendingAttempt { get; set; }
            public Action OnConnect { get; set; }
            public Action OnClose { get; set; }
            public Action<string> OnSend { get; set; }

            public bool IsOpen => _isOpen;

            public event EventHandler<WebSocketMessage> Message;
            public event EventHandler<WebSocketError> Error { add { } remove { } }
            public event EventHandler<WebSocketCloseData> Closed;
            public event EventHandler Open
            {
                add => _open += value;
                remove => _open -= value;
            }

            public void Initialize(string url, string sessionToken = null)
            {
                InitializedUrls.Enqueue(url);
            }

            public void Send(string data)
            {
                SentMessages.Enqueue(data);
                OnSend?.Invoke(data);
            }

            public void Connect()
            {
                Interlocked.Increment(ref _connectCount);
                if (OnConnect != null)
                {
                    OnConnect();
                    return;
                }

                SimulateOpen();
            }

            public void Close()
            {
                Interlocked.Increment(ref _closeCount);
                if (!_isOpen)
                {
                    Interlocked.Increment(ref _closeWhileNotOpenCount);
                }

                OnClose?.Invoke();

                var wasOpenOrPending = _isOpen || HasPendingAttempt;
                _isOpen = false;
                HasPendingAttempt = false;
                if (wasOpenOrPending)
                {
                    Closed?.Invoke(this, new WebSocketCloseData(0, string.Empty, true));
                }
            }

            public void SimulateOpen()
            {
                HasPendingAttempt = false;
                _isOpen = true;
                _open?.Invoke(this, EventArgs.Empty);
            }

            public void SimulatePeerDrop()
            {
                _isOpen = false;
            }

            public void EmitTextMessage(string json)
            {
                Message?.Invoke(this, new WebSocketMessage(this, new WebSocketClientWrapper.TextMessage { Message = json }));
            }
        }
    }
}
