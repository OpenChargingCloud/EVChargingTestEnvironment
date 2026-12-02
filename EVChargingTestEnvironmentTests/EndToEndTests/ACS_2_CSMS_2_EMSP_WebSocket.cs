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

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.WebSockets;
using cloud.charging.open.protocols.WWCP.Node.Logins;

using Station  = cloud.charging.open.ChargingStation.ChargingStation;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// ACS_2_CSMS_2_EMSP over WebSockets: the station signs in to the station
    /// port of the CSMS with a password and speaks OCPP 2.1; the EMSP connects
    /// to the same port, which hosts OCPI beside OCPP, under the login "DE-GDF"
    /// and a password, and speaks OCPI 2.3.0. Each variant says the encoding of
    /// both lines: JSON, or CBOR.
    /// </summary>
    public abstract class ACS_2_CSMS_2_EMSP_WebSocket : ACS_2_CSMS_2_EMSP
    {

        #region TheStationsWayIn(NewStation, Login)

        /// <summary>
        /// A WebSocket of the station port, and a password.
        /// </summary>
        protected override (URL URL, String? Credentials, String? SshHostKey) TheStationsWayIn(Station  NewStation,
                                                                                             User_Id  Login)
        {

            Assert.That(CSMS.WebSocketLogins.TrySetPasswordAuthentication(Login, ThePassword, null, I18NString.Create("tests"), out var error), Is.True, error);

            Assert.That(NewStation.Connections.TryAddPasswordAuthentication(Login, ThePassword, I18NString.Create("The CSMS"), out var credentials, out error), Is.True, error);

            return (URL.Parse($"ws://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value}"), credentials, null);

        }

        #endregion

        #region ListenToTheCSMS()

        /// <summary>
        /// The station port: the WebSocket server of OCPP, and beside it on the
        /// same port, one of OCPI per version.
        /// </summary>
        protected override void ListenToTheCSMS()
        {

            foreach (var server in new[] { (WWCPWebSocketServer) CSMS.StationServer! }.Concat(CSMS.OCPIServer!.Servers))
            {

                server.OnCBORMessageReceived += (timestamp, server, connection, messageTimestamp, eventTrackingId, sourceNodeId, message, cancellationToken) => {
                    Heard(true,  connection.Subprotocol);
                    return Task.CompletedTask;
                };

                server.OnJSONMessageReceived += (timestamp, server, connection, messageTimestamp, eventTrackingId, sourceNodeId, message, cancellationToken) => {
                    Heard(false, connection.Subprotocol);
                    return Task.CompletedTask;
                };

            }

        }

        #endregion

        #region TheEMSPsWayIn(Login)

        /// <summary>
        /// A WebSocket of the station port that ends with the EMSP's login, and
        /// a password.
        /// </summary>
        protected override (URL URL, String? Credentials, String? SshHostKey) TheEMSPsWayIn(User_Id Login)
        {

            Assert.That(CSMS.WebSocketLogins.TrySetPasswordAuthentication(Login, ThePassword, null, I18NString.Create("tests"), out var error), Is.True, error);

            Assert.That(TheEMSP.Connections.TryAddPasswordAuthentication(Login, ThePassword, I18NString.Create("The CSMS"), out var credentials, out error), Is.True, error);

            return (URL.Parse($"ws://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value}/{Login}"), credentials, null);

        }

        #endregion

    }

}
