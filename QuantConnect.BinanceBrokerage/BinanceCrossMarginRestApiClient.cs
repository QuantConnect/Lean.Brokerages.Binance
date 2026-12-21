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

using System.Collections.Generic;
using System.Net;
using Newtonsoft.Json;
using QuantConnect.Brokerages.Binance.Converters;
using QuantConnect.Securities;
using QuantConnect.Util;
using RestSharp;
using Order = QuantConnect.Orders.Order;

namespace QuantConnect.Brokerages.Binance
{
    /// <summary>
    /// Binance Cross Margin REST API implementation
    /// </summary>
    public class BinanceCrossMarginRestApiClient : BinanceBaseRestApiClient
    {
        /// <summary>
        /// The Api prefix
        /// </summary>
        /// <remarks>Depends on SPOT,MARGIN, Futures trading</remarks>
        protected override string ApiPrefix => "/sapi/v1/margin";

        /// <summary>
        /// The websocket prefix
        /// </summary>
        /// <remarks>Depends on SPOT,MARGIN, Futures trading</remarks>
        protected override string WsPrefix => "/sapi/v1";

        /// <summary>
        /// Ticker Price Change Statistics Endpoint
        /// </summary>
        protected override string TickerPriceChangeStatisticsEndpoint => "/api/v3/ticker/24hr";

        /// <summary>
        /// The user data stream endpoint
        /// </summary>
        protected override string UserDataStreamEndpoint => "/sapi/v2/margin/listen-key";

        /// <summary>
        /// Creates a new instance
        /// </summary>
        public BinanceCrossMarginRestApiClient(
            ISymbolMapper symbolMapper,
            ISecurityProvider securityProvider,
            string apiKey,
            string apiSecret,
            string restApiUrl,
            RateGate restRateLimiter
            )
            : base(symbolMapper, securityProvider, apiKey, apiSecret, restApiUrl, restRateLimiter)
        {
        }

        protected override JsonConverter CreateAccountConverter() => new MarginAccountConverter();

        protected override IDictionary<string, object> CreateOrderBody(Order order)
        {
            var body = base.CreateOrderBody(order);
            body["isisolated"] = "FALSE";
            body["sideEffectType"] = "MARGIN_BUY";

            return body;
        }

        /// <summary>
        /// Extends the listen key validity, the v2 endpoint takes no listen key in the body
        /// </summary>
        public override bool SessionKeepAlive()
        {
            var request = new RestRequest(UserDataStreamEndpoint, Method.PUT);
            request.AddHeader(KeyHeader, ApiKey);
            return ExecuteRestRequest(request).StatusCode == HttpStatusCode.OK;
        }

        /// <summary>
        /// Closes the listen key, the v2 endpoint takes no listen key in the body
        /// </summary>
        public override void StopSession()
        {
            var request = new RestRequest(UserDataStreamEndpoint, Method.DELETE);
            request.AddHeader(KeyHeader, ApiKey);
            if (ExecuteRestRequest(request).StatusCode == HttpStatusCode.OK)
            {
                SessionId = null;
            }
        }
    }
}
