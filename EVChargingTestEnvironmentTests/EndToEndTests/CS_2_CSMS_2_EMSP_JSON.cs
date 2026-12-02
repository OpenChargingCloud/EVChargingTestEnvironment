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
    /// ACS_2_CSMS_2_EMSP in JSON: the station speaks OCPP 2.1 in JSON over a
    /// WebSocket to the CSMS, signing in with a password, and the CSMS asks the
    /// EMSP over HTTP - a POST to {uid}/authorize of its tokens module, as the
    /// EMSP has no line of OCPI to the CSMS.
    /// </summary>
    [TestFixture]
    public class CS_2_CSMS_2_EMSP_JSON : ACS_2_CSMS_2_EMSP
    {

        /// <summary>
        /// The station speaks OCPP 2.1 in JSON.
        /// </summary>
        protected override String  StationEncoding
            => "json";

        /// <summary>
        /// The CSMS asks the EMSP over HTTP.
        /// </summary>
        protected override String  AskedOver
            => "HTTP";

    }

}
