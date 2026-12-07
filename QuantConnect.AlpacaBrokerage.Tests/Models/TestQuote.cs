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
using Alpaca.Markets;
using System.Collections.Generic;

namespace QuantConnect.Brokerages.Alpaca.Tests.Models;

public record TestQuote(string Symbol) : IQuote
{
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public string BidExchange { get; init; } = "C";
    public string AskExchange { get; init; } = "C";
    public decimal BidPrice { get; init; } = 1m;
    public decimal AskPrice { get; init; } = 1.1m;
    public decimal BidSize { get; init; } = 1m;
    public decimal AskSize { get; init; } = 1m;
    public string Tape { get; init; }
    public IReadOnlyList<string> Conditions { get; init; } = [];
}
