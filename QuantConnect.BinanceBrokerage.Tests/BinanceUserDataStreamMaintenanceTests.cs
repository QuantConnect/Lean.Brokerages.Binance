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
using System.Linq;
using NUnit.Framework;
using Newtonsoft.Json;
using QuantConnect.Util;
using QuantConnect.Interfaces;
using QuantConnect.Securities;
using System.Collections.Generic;
using QuantConnect.Brokerages.Binance.Messages;
using QuantConnect.Lean.Engine.DataFeeds;

namespace QuantConnect.Brokerages.Binance.Tests
{
    [TestFixture]
    public class BinanceUserDataStreamMaintenanceTests
    {
        private const string DataWebSocketUrl = "wss://stream.binance.com:9443/ws";
        private const string OrderWebSocketUrl = "wss://ws-api.binance.com:9443/ws-api/v3";

        [Test]
        public void FailedDailyRestartIsRetriedAndReported()
        {
            var start = DateTime.UtcNow;
            using var brokerage = CreateConnectedBrokerage(DataWebSocketUrl, AccountType.Cash, out var webSocket, out var apiClient, out var messages);
            apiClient.CreateListenKeyFailures = 2;

            var dailyRestart = start + TimeSpan.FromHours(23.5) + TimeSpan.FromMinutes(1);
            Assert.AreEqual(TimeSpan.FromSeconds(1), brokerage.RunUserStreamMaintenance(dailyRestart));
            Assert.AreEqual(TimeSpan.FromSeconds(2), brokerage.RunUserStreamMaintenance(dailyRestart + TimeSpan.FromSeconds(1)));
            Assert.IsFalse(webSocket.IsOpen);
            Assert.AreEqual(new[] { BrokerageMessageType.Disconnect }, messages);

            Assert.AreEqual(TimeSpan.FromMinutes(30), brokerage.RunUserStreamMaintenance(dailyRestart + TimeSpan.FromSeconds(3)));
            Assert.IsTrue(webSocket.IsOpen);
            Assert.AreEqual(2, webSocket.ConnectCount);
            Assert.AreEqual(new[] { BrokerageMessageType.Disconnect, BrokerageMessageType.Reconnect }, messages);
        }

        [Test]
        public void FailedKeepAliveKeepsTheStreamUntilTheListenKeyIsAboutToExpire()
        {
            var start = DateTime.UtcNow;
            using var brokerage = CreateConnectedBrokerage(DataWebSocketUrl, AccountType.Cash, out var webSocket, out var apiClient, out var messages);
            apiClient.KeepAliveSucceeds = false;

            Assert.AreEqual(TimeSpan.FromSeconds(1), brokerage.RunUserStreamMaintenance(start + TimeSpan.FromMinutes(31)));
            Assert.AreEqual(TimeSpan.FromSeconds(2), brokerage.RunUserStreamMaintenance(start + TimeSpan.FromMinutes(54)));
            Assert.AreEqual(2, apiClient.KeepAliveCount);
            Assert.AreEqual(1, webSocket.ConnectCount);
            Assert.IsTrue(webSocket.IsOpen);

            // 55 minutes after the last keep-alive the listen key is replaced
            Assert.AreEqual(TimeSpan.FromMinutes(30), brokerage.RunUserStreamMaintenance(start + TimeSpan.FromMinutes(56)));
            Assert.AreEqual(2, apiClient.CreateListenKeyCount);
            Assert.AreEqual(2, webSocket.ConnectCount);
            Assert.IsTrue(webSocket.IsOpen);
            Assert.IsEmpty(messages);
        }

        [TestCase(DataWebSocketUrl, AccountType.Cash)]
        [TestCase(OrderWebSocketUrl, AccountType.Margin)]
        public void KeepAlivePostponesTheListenKeyReplacement(string orderWebSocketUrl, AccountType accountType)
        {
            var start = DateTime.UtcNow;
            using var brokerage = CreateConnectedBrokerage(orderWebSocketUrl, accountType, out var webSocket, out var apiClient, out _);

            Assert.AreEqual(TimeSpan.FromMinutes(30), brokerage.RunUserStreamMaintenance(start + TimeSpan.FromMinutes(31)));
            brokerage.RunUserStreamMaintenance(start + TimeSpan.FromMinutes(56));

            Assert.AreEqual(1, apiClient.KeepAliveCount);
            Assert.AreEqual(1, apiClient.CreateListenKeyCount);
            Assert.AreEqual(1, webSocket.ConnectCount);
        }

        [TestCase(AccountType.Cash)]
        public void StreamsWithoutListenKeyKeepAliveOnlyRestartDaily(AccountType accountType)
        {
            var start = DateTime.UtcNow;
            using var brokerage = CreateConnectedBrokerage(OrderWebSocketUrl, accountType, out var webSocket, out var apiClient, out var messages);

            Assert.Greater(brokerage.RunUserStreamMaintenance(start + TimeSpan.FromMinutes(31)), TimeSpan.FromHours(22));
            Assert.AreEqual(0, apiClient.KeepAliveCount);
            Assert.AreEqual(1, webSocket.ConnectCount);

            brokerage.RunUserStreamMaintenance(start + TimeSpan.FromHours(23.5) + TimeSpan.FromMinutes(1));
            Assert.AreEqual(2, webSocket.ConnectCount);
            Assert.IsTrue(webSocket.IsOpen);
            Assert.IsEmpty(messages);
        }

        [Test]
        public void DisconnectStopsTheMaintenance()
        {
            var start = DateTime.UtcNow;
            using var brokerage = CreateConnectedBrokerage(DataWebSocketUrl, AccountType.Cash, out var webSocket, out var apiClient, out _);

            brokerage.Disconnect();

            Assert.AreEqual(System.Threading.Timeout.InfiniteTimeSpan, brokerage.RunUserStreamMaintenance(start + TimeSpan.FromHours(24)));
            Assert.IsFalse(webSocket.IsOpen);
            Assert.AreEqual(1, apiClient.CreateListenKeyCount);
            Assert.AreEqual(0, apiClient.KeepAliveCount);
        }

        private static TestBinanceBrokerage CreateConnectedBrokerage(string orderWebSocketUrl, AccountType accountType,
            out FakeWebSocket webSocket, out FakeRestApiClient apiClient, out List<BrokerageMessageType> messages)
        {
            var algorithm = new Mock<IAlgorithm>();
            algorithm.Setup(a => a.BrokerageModel).Returns(new BinanceBrokerageModel(accountType));

            webSocket = new FakeWebSocket();
            apiClient = new FakeRestApiClient();
            var brokerage = new TestBinanceBrokerage(orderWebSocketUrl, algorithm.Object, webSocket, apiClient);

            var connectionMessages = new List<BrokerageMessageType>();
            brokerage.Message += (_, message) =>
            {
                if (message.Type is BrokerageMessageType.Disconnect or BrokerageMessageType.Reconnect)
                {
                    connectionMessages.Add(message.Type);
                }
            };
            messages = connectionMessages;

            // The user data stream connects once the REST client is first used
            brokerage.Connect();
            brokerage.GetCashBalance();
            Assert.IsTrue(webSocket.IsOpen);
            return brokerage;
        }

        private sealed class TestBinanceBrokerage : BinanceBrokerage
        {
            private readonly IWebSocket _webSocket;
            private readonly BinanceBaseRestApiClient _apiClient;

            public TestBinanceBrokerage(string orderWebSocketUrl, IAlgorithm algorithm, IWebSocket webSocket, BinanceBaseRestApiClient apiClient)
                : base(Market.Binance)
            {
                _webSocket = webSocket;
                _apiClient = apiClient;
                Initialize(DataWebSocketUrl, orderWebSocketUrl, "https://localhost", "key", "secret", algorithm, new AggregationManager(), null, Market.Binance);
            }

            internal override IWebSocket CreateUserDataWebSocket() => _webSocket;

            protected override BinanceBaseRestApiClient GetApiClient(ISymbolMapper symbolMapper, ISecurityProvider securityProvider,
                string restApiUrl, string apiKey, string apiSecret, RateGate rateGate) => _apiClient;
        }

        private sealed class FakeRestApiClient : BinanceBaseRestApiClient
        {
            public int CreateListenKeyCount { get; private set; }
            public int KeepAliveCount { get; private set; }
            public int CreateListenKeyFailures { get; set; }
            public bool KeepAliveSucceeds { get; set; } = true;

            public FakeRestApiClient()
                : base(null, null, "key", "secret", "https://localhost", new RateGate(100, TimeSpan.FromSeconds(1)))
            {
            }

            protected override JsonConverter CreateAccountConverter() => null;

            public override BalanceEntry[] GetCashBalance() => Array.Empty<BalanceEntry>();

            public override string CreateListenKey()
            {
                if (CreateListenKeyFailures > 0)
                {
                    CreateListenKeyFailures--;
                    throw new InvalidOperationException("Service unavailable");
                }
                CreateListenKeyCount++;
                return $"listen-key-{CreateListenKeyCount}";
            }

            public override bool SessionKeepAlive()
            {
                KeepAliveCount++;
                return KeepAliveSucceeds;
            }

            public override void StopSession()
            {
            }
        }

        private sealed class FakeWebSocket : IWebSocket
        {
            public int ConnectCount { get; private set; }
            public bool IsOpen { get; private set; }

            public event EventHandler<WebSocketMessage> Message { add { } remove { } }
            public event EventHandler<WebSocketError> Error { add { } remove { } }
            public event EventHandler Open;
            public event EventHandler<WebSocketCloseData> Closed;

            public void Initialize(string url, string sessionToken = null)
            {
            }

            public void Send(string data)
            {
            }

            public void Connect()
            {
                ConnectCount++;
                IsOpen = true;
                Open?.Invoke(this, EventArgs.Empty);
            }

            public void Close()
            {
                if (IsOpen)
                {
                    IsOpen = false;
                    Closed?.Invoke(this, new WebSocketCloseData(0, string.Empty, true));
                }
            }
        }
    }
}
