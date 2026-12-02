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
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Connections;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// ACS_2_CSMS_2_EMSP over the EMSP's line: the station speaks OCPP 2.1 to
    /// the CSMS, and the EMSP is connected to the CSMS over a line of OCPI
    /// 2.3.0 - the operator's real-time authorization goes to the EMSP as the
    /// OCPI message AuthorizeToken over that line, and not as a POST over HTTP.
    /// Both lines speak one encoding, JSON or CBOR, and each variant says which,
    /// and what the lines are: WebSockets, or SSH.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The cards, and what becomes of them, are those of ACS_2_CSMS_2_EMSP:
    /// every case of it runs over the lines. What the lines carried is checked
    /// on top: the encoding of the variant, and no other, over both.
    /// </para>
    /// <para>
    /// The EMSP connects to the CSMS, which serves OCPI beside OCPP, under a
    /// login that names its party, "DE-GDF": that is how the CSMS knows the
    /// line is the one of the EMSP whose card it is.
    /// </para>
    /// </remarks>
    public abstract class ACS_2_CSMS_2_EMSP_OverTheLine : ACS_2_CSMS_2_EMSP
    {

        #region Data

        private String?  emspConnection;

        /// <summary>
        /// The frames that reached the CSMS, by the subprotocol of their
        /// connection: CBOR, and JSON.
        /// </summary>
        private readonly ConcurrentQueue<String>  cborAtTheCSMS  = new ();
        private readonly ConcurrentQueue<String>  jsonAtTheCSMS  = new ();

        #endregion

        #region How the lines are spoken

        /// <summary>
        /// The encoding both lines speak: "json" or "cbor".
        /// </summary>
        protected abstract String  Encoding { get; }

        private Boolean IsCBOR
            => Encoding == "cbor";

        /// <summary>
        /// The station speaks OCPP 2.1 in the encoding of the lines.
        /// </summary>
        protected override String  StationEncoding
            => Encoding;

        /// <summary>
        /// The CSMS asks the EMSP over the line of OCPI 2.3.0 in the encoding
        /// of the lines: "ocpi2.3.0" or "ocpi2.3.0cbor".
        /// </summary>
        protected override String  AskedOver
            => IsCBOR
                   ? OCPIWireNames.CBOROf       (OCPIVersion)
                   : OCPIWireNames.SubprotocolOf(OCPIVersion);

        /// <summary>
        /// The subprotocol of OCPP 2.1 in the encoding of the lines: "ocpp2.1"
        /// or "ocpp2.1cbor".
        /// </summary>
        private String  OCPPSubprotocol
            => IsCBOR ? "ocpp2.1cbor" : "ocpp2.1";

        /// <summary>
        /// Listen to what reaches the servers of the CSMS the station and the
        /// EMSP connect to, and tell <see cref="Heard(Boolean, String?)"/> of
        /// each frame.
        /// </summary>
        protected abstract void ListenToTheCSMS();

        /// <summary>
        /// A frame that reached the CSMS: CBOR or JSON, over a connection of
        /// the given subprotocol.
        /// </summary>
        protected void Heard(Boolean  IsCBOR,
                             String?  Subprotocol)
        {
            (IsCBOR ? cborAtTheCSMS : jsonAtTheCSMS).Enqueue(Subprotocol ?? "");
        }

        /// <summary>
        /// Where the EMSP connects to, and what it signs in with: its login at
        /// the CSMS, the URL - which the CSMS writes down as well -, the
        /// credentials of the EMSP - if any -, and the host key it pins - if any.
        /// </summary>
        /// <param name="Login">The login the EMSP signs in under: its party, "DE-GDF".</param>
        protected abstract (URL URL, String? Credentials, String? SshHostKey) TheEMSPsWayIn(User_Id Login);

        /// <summary>
        /// The EMSP connects to the CSMS over OCPI 2.3.0 in the encoding of the
        /// lines, under the login "DE-GDF" - and the CSMS writes it down as an
        /// EMSP that connects to it.
        /// </summary>
        protected override async Task AfterThePeering()
        {

            ListenToTheCSMS();

            var login                           = User_Id.Parse($"{TheEMSP.PartyId.CountryCode}-{TheEMSP.PartyId.PartyId}");
            var (door, credentials, sshHostKey) = TheEMSPsWayIn(login);

            // The CSMS: the EMSP, written down as one that connects to it.
            Assert.That(CSMS.Connections.TryAddConnection(I18NString.Create("The EMSP, connecting"),
                                                          door,
                                                          "EMSP",
                                                          true,
                                                          null,
                                                          null,
                                                          out var inbound,
                                                          out var error,
                                                          Inbound:      true,
                                                          OCPIVersion:  OCPIVersion),
                        Is.True, error);

            // The EMSP: the connection to the CSMS, a CPO, in the encoding of the lines.
            Assert.That(TheEMSP.Connections.TryAddConnection(I18NString.Create($"The CSMS, over {Encoding.ToUpperInvariant()}"),
                                                             door,
                                                             "CPO",
                                                             true,
                                                             credentials,
                                                             null,
                                                             out emspConnection,
                                                             out error,
                                                             SshHostKey:   sshHostKey,
                                                             Encoding:     Encoding,
                                                             OCPIVersion:  OCPIVersion),
                        Is.True, error);

            await Until(() => TheEMSP.ConnectionStates.TryGetValue(emspConnection!, out var state) && state.Status == ConnectionStatus.Connected,
                        $"The EMSP connecting to the CSMS over OCPI in {Encoding.ToUpperInvariant()}");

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


        #region BothLines_SpeakTheEncoding()

        /// <summary>
        /// A card its EMSP is asked about: the station's Authorize reaches the
        /// CSMS in the encoding of the lines, the CSMS asks the EMSP in it over
        /// the EMSP's line, and neither line carries the other encoding.
        /// </summary>
        [Test]
        public async Task BothLines_SpeakTheEncoding()
        {

            await TheEMSPIssues(AskedCard, "NEVER");

            var (started, _, error) = await TheStation.StartLocally(null, AskedCard);

            Assert.That(started, Is.Not.Null, $"The card its EMSP allows did not start a session: {error}{Story()}");

            var encoding = Encoding.ToUpperInvariant();
            var ocpp     = OCPPSubprotocol;
            var ocpi     = AskedOver;
            var spoken   = IsCBOR ? cborAtTheCSMS : jsonAtTheCSMS;
            var other    = IsCBOR ? jsonAtTheCSMS : cborAtTheCSMS;

            Assert.Multiple(() => {

                Assert.That(TheStation.SubprotocolInUseOf(TheStation.Connections.Connections.First(connection => connection.Id == TheStationsConnection)),
                            Is.EqualTo(ocpp), $"The station did not agree on OCPP 2.1 in {encoding}.");

                Assert.That(TheEMSP.SubprotocolInUseOf(TheEMSP.Connections.Connections.First(connection => connection.Id == emspConnection)),
                            Is.EqualTo(ocpi), $"The EMSP did not agree on OCPI {OCPIVersion} in {encoding}.");

                Assert.That(spoken.Count(subprotocol => subprotocol == ocpp), Is.GreaterThan(0), $"No {encoding} of OCPP reached the CSMS.{Story()}");
                Assert.That(spoken.Count(subprotocol => subprotocol == ocpi), Is.GreaterThan(0), $"No {encoding} of OCPI reached the CSMS - the EMSP's answer.{Story()}");
                Assert.That(other,                                            Is.Empty,          $"{(IsCBOR ? "JSON" : "CBOR")} reached the CSMS.");

                Assert.That(AskedOverTheWay(AskedCard), Is.True,        $"The CSMS did not say it asked the EMSP over {ocpi}.{Story()}");
                Assert.That(AskedAtTheEMSP(AskedCard),  Is.EqualTo(1),  $"The EMSP was not asked about the card once.{Story()}");

            });

        }

        #endregion

    }

}
