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
using System.Collections.Generic;
using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Brokerages.Binance.Converters;
using QuantConnect.Logging;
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
        /// Maximum time spent verifying whether an untracked external margin order belongs to Cross Margin
        /// while holding the WebSocket concurrent message handler lock.
        /// </summary>
        internal TimeSpan ExternalOrderLookupTimeout { get; set; } = TimeSpan.FromSeconds(5);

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
        /// Margin User Data Stream v2 PUT/DELETE endpoints authenticate via <see cref="BinanceBaseRestApiClient.KeyHeader"/> only, with no form body.
        /// </summary>
        private protected override bool IncludeListenKeyInSessionRequests => false;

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
        /// Confirms whether an untracked external order belongs to the Cross Margin account by querying
        /// <c>GET /sapi/v1/margin/order</c> with <c>isIsolated=FALSE</c>, since the Margin User Data Stream v2
        /// delivers both cross and isolated margin execution reports with identical event fields.
        /// </summary>
        internal override bool IsOrderInAccountScope(string symbol, string orderId)
        {
            if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(orderId))
            {
                WarnUnverifiableExternalOrder(symbol, orderId, -1, "Missing symbol or order ID.");
                return false;
            }

            try
            {
                var request = new RestRequest($"{ApiPrefix}/order", Method.GET);
                var parameters = new Dictionary<string, object>
                {
                    ["symbol"] = symbol,
                    ["orderId"] = orderId,
                    ["isIsolated"] = "FALSE"
                };

                var response = ExecuteBoundedRestRequestWithSignature(request, parameters, ExternalOrderLookupTimeout);
                if (response == null)
                {
                    WarnUnverifiableExternalOrder(symbol, orderId, -1, "Lookup timed out waiting for rate limiter.");
                    return false;
                }

                if (response.ResponseStatus != ResponseStatus.Completed)
                {
                    WarnUnverifiableExternalOrder(symbol, orderId, (int)response.StatusCode,
                        $"Request failed ({response.ResponseStatus}): {response.ErrorMessage}");
                    return false;
                }

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var content = JObject.Parse(response.Content);
                    var isIsolatedToken = content["isIsolated"];
                    if (isIsolatedToken != null && bool.TryParse(isIsolatedToken.ToString(), out var isIsolated) && isIsolated)
                    {
                        Log.Debug($"BinanceCrossMarginRestApiClient.IsOrderInAccountScope(): Skipping isolated margin order {orderId} ({symbol}).");
                        return false;
                    }

                    var returnedOrderId = content["orderId"]?.ToString();
                    var returnedSymbol = content["symbol"]?.Value<string>();
                    if (string.Equals(returnedOrderId, orderId, StringComparison.Ordinal) &&
                        string.Equals(returnedSymbol, symbol, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    WarnUnverifiableExternalOrder(symbol, orderId, (int)response.StatusCode, $"Unexpected response content: {response.Content}");
                    return false;
                }

                if (response.StatusCode == HttpStatusCode.BadRequest || response.StatusCode == HttpStatusCode.NotFound)
                {
                    int? errorCode = null;
                    if (!string.IsNullOrWhiteSpace(response.Content))
                    {
                        try
                        {
                            errorCode = JObject.Parse(response.Content)["code"]?.Value<int>();
                        }
                        catch (JsonException)
                        {
                        }
                    }

                    if (errorCode is -2013 or -3028)
                    {
                        Log.Debug($"BinanceCrossMarginRestApiClient.IsOrderInAccountScope(): Skipping non-cross margin order {orderId} ({symbol}) (code {errorCode}).");
                        return false;
                    }

                    WarnUnverifiableExternalOrder(symbol, orderId, errorCode ?? (int)response.StatusCode,
                        $"HTTP {(int)response.StatusCode} {response.StatusDescription}, Content: {response.Content}");
                    return false;
                }

                WarnUnverifiableExternalOrder(symbol, orderId, (int)response.StatusCode,
                    $"HTTP {(int)response.StatusCode} {response.StatusDescription}, Content: {response.Content}");
                return false;
            }
            catch (Exception ex)
            {
                WarnUnverifiableExternalOrder(symbol, orderId, -1, ex.Message);
                return false;
            }
        }

        private void WarnUnverifiableExternalOrder(string symbol, string orderId, int code, string reason)
        {
            OnMessage(new BrokerageMessageEvent(
                BrokerageMessageType.Warning,
                code,
                $"BinanceCrossMarginRestApiClient: Unable to verify external order {orderId} ({symbol}) as a cross-margin order; skipping notification. {reason}"));
        }
    }
}
