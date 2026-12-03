/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of the EV charging test environment
 * <https://github.com/OpenChargingCloud/EVChargingTestEnvironment>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using NUnit.Framework;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// CS --OCPP: WS/CBOR-> CSMS --OCPI: WS/CBOR-> EMSP: the station speaks
    /// OCPP 2.1 in CBOR ("ocpp2.1cbor") over a WebSocket of the station port of
    /// the CSMS, and the EMSP OCPI 2.3.0 in CBOR ("ocpi2.3.0cbor") over another
    /// - both over mutual TLS, signed in with their certificates.
    /// </summary>
    [TestFixture]
    public class CS_2_CSMS_2_EMSP_WebSocket_CBOR : ACS_2_CSMS_2_EMSP_WebSocket
    {

        /// <summary>
        /// Both lines speak CBOR.
        /// </summary>
        protected override String  Encoding
            => "cbor";

    }

}
