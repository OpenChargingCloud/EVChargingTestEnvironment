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

using System.Collections.Concurrent;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.OCPI.Transport;
using cloud.charging.open.protocols.WWCP.WebSockets;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Connections;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// CS_2_CSMS_2_EMSP over CBOR: the station speaks OCPP 2.1 in CBOR over its
    /// WebSocket to the CSMS ("ocpp2.1cbor"), and the EMSP is connected to the
    /// CSMS over a WebSocket of OCPI 2.2.1 in CBOR ("ocpi2.2.1cbor") - the
    /// operator's real-time authorization goes to the EMSP as the OCPI message
    /// AuthorizeToken over that line, and not as a POST over HTTP.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cards, and what becomes of them, are those of CS_2_CSMS_2_EMSP: every
    /// test of it runs here again, over CBOR. What the lines carried is checked
    /// on top: CBOR, and no JSON, over both.
    /// </para>
    /// <para>
    /// The EMSP connects to the station port of the CSMS, which hosts OCPI beside
    /// OCPP, under a login that names its party, "DE-GDF": that is how the CSMS
    /// knows the line is the one of the EMSP whose card it is.
    /// </para>
    /// </remarks>
    [TestFixture]
    public class CS_2_CSMS_2_EMSP_CBOR : CS_2_CSMS_2_EMSP
    {

        #region Data

        private const String  OCPIVersion  = "2.2.1";

        private String?       emspConnection;

        /// <summary>
        /// The frames that reached the station port of the CSMS, by the
        /// subprotocol of their connection: CBOR, and JSON.
        /// </summary>
        private readonly ConcurrentQueue<String>  cborAtTheCSMS  = new ();
        private readonly ConcurrentQueue<String>  jsonAtTheCSMS  = new ();

        #endregion

        #region How the lines are spoken

        /// <summary>
        /// The station speaks OCPP 2.1 in CBOR.
        /// </summary>
        protected override String  StationEncoding
            => "cbor";

        /// <summary>
        /// The CSMS asks the EMSP over the line of OCPI 2.2.1 in CBOR.
        /// </summary>
        protected override String  AskedOver
            => OCPIWireNames.CBOROf(OCPIVersion);

        /// <summary>
        /// The EMSP connects to the station port of the CSMS, over OCPI 2.2.1
        /// in CBOR, under the login "DE-GDF" and a password - and the CSMS
        /// writes it down as an EMSP that connects to it.
        /// </summary>
        protected override async Task AfterThePeering()
        {

            var login  = User_Id.Parse($"{TheEMSP.PartyId.CountryCode}-{TheEMSP.PartyId.PartyId}");
            var door   = URL.Parse($"ws://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value}/{login}");

            // The station port: the WebSocket server of OCPP, and beside it on
            // the same port, one of OCPI per version.
            foreach (var server in new[] { (WWCPWebSocketServer) CSMS.StationServer! }.Concat(CSMS.OCPIServer!.Servers))
            {

                server.OnCBORMessageReceived += (timestamp, server, connection, messageTimestamp, eventTrackingId, sourceNodeId, message, cancellationToken) => {
                    cborAtTheCSMS.Enqueue(connection.Subprotocol ?? "");
                    return Task.CompletedTask;
                };

                server.OnJSONMessageReceived += (timestamp, server, connection, messageTimestamp, eventTrackingId, sourceNodeId, message, cancellationToken) => {
                    jsonAtTheCSMS.Enqueue(connection.Subprotocol ?? "");
                    return Task.CompletedTask;
                };

            }

            // The CSMS: the EMSP's login, and the EMSP written down as one that
            // connects to it.
            Assert.That(CSMS.WebSocketLogins.TrySetPasswordAuthentication(login, ThePassword, null, I18NString.Create("tests"), out var error), Is.True, error);

            Assert.That(CSMS.Connections.TryAddConnection(I18NString.Create("The EMSP, connecting"),
                                                          door,
                                                          "EMSP",
                                                          true,
                                                          null,
                                                          null,
                                                          out var inbound,
                                                          out error,
                                                          Inbound:      true,
                                                          OCPIVersion:  OCPIVersion),
                        Is.True, error);

            // The EMSP: the connection to the CSMS, a CPO, in CBOR.
            Assert.That(TheEMSP.Connections.TryAddPasswordAuthentication(login, ThePassword, I18NString.Create("The CSMS"), out var credentials, out error), Is.True, error);

            Assert.That(TheEMSP.Connections.TryAddConnection(I18NString.Create("The CSMS, over CBOR"),
                                                             door,
                                                             "CPO",
                                                             true,
                                                             credentials,
                                                             null,
                                                             out emspConnection,
                                                             out error,
                                                             Encoding:     "cbor",
                                                             OCPIVersion:  OCPIVersion),
                        Is.True, error);

            await Until(() => TheEMSP.ConnectionStates.TryGetValue(emspConnection!, out var state) && state.Status == ConnectionStatus.Connected,
                        "The EMSP connecting to the CSMS over OCPI in CBOR");

            await Until(() => CSMS.ConnectionStates.TryGetValue(inbound!, out var state) && state.Status == ConnectionStatus.Connected,
                        "The CSMS letting the EMSP in");

        }

        #endregion

        #region TearDown

        [TearDown]
        public void ForgetTheFrames()
        {
            emspConnection = null;
            cborAtTheCSMS.Clear();
            jsonAtTheCSMS.Clear();
        }

        #endregion


        #region BothLines_SpeakCBOR()

        /// <summary>
        /// A card its EMSP is asked about: the station's Authorize reaches the
        /// CSMS in CBOR, the CSMS asks the EMSP in CBOR over the EMSP's line,
        /// and neither line carries JSON.
        /// </summary>
        [Test]
        public async Task BothLines_SpeakCBOR()
        {

            await TheEMSPIssues(AskedCard, "NEVER");

            var (started, _, error) = await TheStation.StartLocally(null, AskedCard);

            Assert.That(started, Is.Not.Null, $"The card its EMSP allows did not start a session: {error}{Story()}");

            var ocpp = "ocpp2.1cbor";
            var ocpi = OCPIWireNames.CBOROf(OCPIVersion);

            Assert.Multiple(() => {

                Assert.That(TheStation.SubprotocolInUseOf(TheStation.Connections.Connections.First(connection => connection.Id == TheStationsConnection)),
                            Is.EqualTo(ocpp), "The station did not agree on OCPP 2.1 in CBOR.");

                Assert.That(TheEMSP.SubprotocolInUseOf(TheEMSP.Connections.Connections.First(connection => connection.Id == emspConnection)),
                            Is.EqualTo(ocpi), "The EMSP did not agree on OCPI 2.2.1 in CBOR.");

                Assert.That(cborAtTheCSMS.Count(subprotocol => subprotocol == ocpp), Is.GreaterThan(0), $"No CBOR of OCPP reached the CSMS.{Story()}");
                Assert.That(cborAtTheCSMS.Count(subprotocol => subprotocol == ocpi), Is.GreaterThan(0), $"No CBOR of OCPI reached the CSMS - the EMSP's answer.{Story()}");
                Assert.That(jsonAtTheCSMS,                                           Is.Empty,          "JSON reached the station port of the CSMS.");

                Assert.That(AskedOverTheWay(AskedCard), Is.True, $"The CSMS did not say it asked the EMSP over {ocpi}.{Story()}");
                Assert.That(AskedAtTheEMSP(AskedCard),  Is.EqualTo(1), $"The EMSP was not asked about the card once.{Story()}");

            });

        }

        #endregion

    }

}
