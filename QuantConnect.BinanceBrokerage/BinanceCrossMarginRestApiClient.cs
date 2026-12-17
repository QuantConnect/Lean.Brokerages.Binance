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
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Brokerages.Binance.Converters;
using QuantConnect.Logging;
using QuantConnect.Securities;
using QuantConnect.Util;
using Order = QuantConnect.Orders.Order;

namespace QuantConnect.Brokerages.Binance
{
    /// <summary>
    /// Binance Cross Margin REST API implementation
    /// </summary>
    public class BinanceCrossMarginRestApiClient : BinanceBaseRestApiClient
    {
        /// <summary>
        /// End-to-end deadline for verifying whether an untracked external margin order belongs to Cross Margin.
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
        /// Margin User Data Stream v2 pushes both cross and isolated margin execution reports with identical event fields.
        /// </summary>
        internal override bool RequiresExternalOrderScopeVerification => true;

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
        internal override async Task<bool> IsOrderInAccountScopeAsync(string symbol, string orderId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(orderId))
            {
                WarnUnverifiableExternalOrder(symbol, orderId, -1, "Missing symbol or order ID.");
                return false;
            }

            try
            {
                var parameters = new Dictionary<string, object>
                {
                    ["symbol"] = symbol,
                    ["orderId"] = orderId,
                    ["isIsolated"] = "FALSE"
                };

                var (statusCode, reasonPhrase, responseContent) = await ExecuteBoundedGetWithSignatureAsync(
                    $"{ApiPrefix}/order",
                    parameters,
                    ExternalOrderLookupTimeout,
                    cancellationToken).ConfigureAwait(false);

                if (statusCode == HttpStatusCode.OK)
                {
                    var content = JObject.Parse(responseContent);
                    var isIsolatedToken = content["isIsolated"];
                    if (isIsolatedToken != null && bool.TryParse(isIsolatedToken.ToString(), out var isIsolated) && isIsolated)
                    {
                        Log.Debug($"BinanceCrossMarginRestApiClient.IsOrderInAccountScopeAsync(): Skipping isolated margin order {orderId} ({symbol}).");
                        return false;
                    }

                    var returnedOrderId = content["orderId"]?.ToString();
                    var returnedSymbol = content["symbol"]?.Value<string>();
                    if (string.Equals(returnedOrderId, orderId, StringComparison.Ordinal) &&
                        string.Equals(returnedSymbol, symbol, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    WarnUnverifiableExternalOrder(symbol, orderId, (int)statusCode, $"Unexpected response content: {responseContent}");
                    return false;
                }

                if (statusCode == HttpStatusCode.BadRequest || statusCode == HttpStatusCode.NotFound)
                {
                    int? errorCode = null;
                    if (!string.IsNullOrWhiteSpace(responseContent))
                    {
                        try
                        {
                            errorCode = JObject.Parse(responseContent)["code"]?.Value<int>();
                        }
                        catch (JsonException)
                        {
                        }
                    }

                    if (errorCode is -2013 or -3028)
                    {
                        Log.Debug($"BinanceCrossMarginRestApiClient.IsOrderInAccountScopeAsync(): Skipping non-cross margin order {orderId} ({symbol}) (code {errorCode}).");
                        return false;
                    }

                    WarnUnverifiableExternalOrder(symbol, orderId, errorCode ?? (int)statusCode,
                        $"HTTP {(int)statusCode} {reasonPhrase}, Content: {responseContent}");
                    return false;
                }

                WarnUnverifiableExternalOrder(symbol, orderId, (int)statusCode,
                    $"HTTP {(int)statusCode} {reasonPhrase}, Content: {responseContent}");
                return false;
            }
            catch (OperationCanceledException)
            {
                // Brokerage/client is shutting down; skip without emitting a spurious warning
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
