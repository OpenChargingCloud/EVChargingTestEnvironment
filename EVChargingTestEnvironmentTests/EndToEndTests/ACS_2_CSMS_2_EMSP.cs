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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.OCPI;
using cloud.charging.open.protocols.OCPI.Transport;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.Configuration;

using cloud.charging.open.ChargingStation;

using WWCPNode    = cloud.charging.open.protocols.WWCP.Node.WWCPNode;
using Management  = cloud.charging.open.CSMS.CSMS;
using Station     = cloud.charging.open.ChargingStation.ChargingStation;
using EMSPv2_3_0  = cloud.charging.open.EMSP.OCPI.OCPIv2_3_0;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// A charging station, its CSMS and an EMSP, end to end: the station speaks
    /// OCPP 2.1 to the CSMS, and the EMSP is connected to the CSMS over a line of
    /// OCPI 2.3.0. What the station says goes on to the EMSP as OCPI, and what
    /// the EMSP asks goes on to the station as OCPP - the things the two
    /// protocols say almost alike.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both lines speak one encoding over one transport, and each variant says
    /// which:
    /// CS_2_CSMS_2_EMSP_WebSocket_JSON and CS_2_CSMS_2_EMSP_WebSocket_CBOR -
    /// over WebSockets of the station port of the CSMS, over mutual TLS, signed
    /// in with client certificates of a CA of the test's own
    /// (ACS_2_CSMS_2_EMSP_WebSocket);
    /// CS_2_CSMS_2_EMSP_SSH_JSON and CS_2_CSMS_2_EMSP_SSH_CBOR - over the SSH
    /// server of the CSMS, signed in with the keys the test hands out
    /// (ACS_2_CSMS_2_EMSP_SSH).
    /// OCPI over HTTP is not what these tests are about.
    /// </para>
    /// <para>
    /// A card: the station sends an OCPP Authorize to its CSMS, the CSMS turns
    /// it into an OCPI real-time authorization - the message AuthorizeToken
    /// over the EMSP's line -, and the EMSP's answer is the station's. The EMSP
    /// says with each token whether it wants to be asked: the whitelist of the
    /// token. NEVER is always asked, and nothing is decided without the EMSP;
    /// ALLOWED_OFFLINE is asked whenever the EMSP can be, and decided by what
    /// it pushed where it cannot. What the EMSP decides at the moment of use
    /// is said by a filter on its authorizations, the library's
    /// OnLocalTokenAuthorization.
    /// </para>
    /// <para>
    /// The status of an EVSE: the station sends an OCPP StatusNotification,
    /// and the CSMS sends the EMSP the EVSE of its location - PutLocation, and
    /// PatchEVSE once the EMSP knows it. Unlocking a connector: the EMSP sends
    /// the OCPI command UNLOCK_CONNECTOR, the CSMS asks the station by OCPP
    /// UnlockConnector, and the CommandResult goes back to the EMSP.
    /// </para>
    /// <para>
    /// Everything is real: the station, the CSMS and the EMSP are the three
    /// programs, peered over OCPI 2.3.0 as RoamingPeeringTests peers them. The
    /// EMSP connects to the CSMS, which serves OCPI beside OCPP, under a login
    /// that names its party, "DE-GDF": that is how the CSMS knows the line is
    /// the one of the EMSP. The EMSP's connection names nobody at the far end,
    /// as no connection of OCPI does: it is the one line it has to a CPO.
    /// </para>
    /// </remarks>
    public abstract partial class ACS_2_CSMS_2_EMSP
    {

        #region Data

        /// <summary>
        /// The version of OCPI the CSMS and the EMSP speak.
        /// </summary>
        protected const String  OCPIVersion    = "2.3.0";

        protected const String  AskedCard      = "04A1A1A1A1A1A1";
        protected const String  BlockedCard    = "04B2B2B2B2B2B2";
        protected const String  NeverCard      = "04C3C3C3C3C3C3";
        protected const String  OfflineCard    = "04D4D4D4D4D4D4";

        /// <summary>
        /// The location of the operator the station stands at.
        /// </summary>
        protected const String  TheLocation    = "LOC1";

        protected static readonly User_Id   StationLogin  = User_Id.Parse("cs001");
        private   static readonly TimeSpan  Patience      = TimeSpan.FromSeconds(30);

        private Management?  csms;
        private EMSP.EMSP?   emsp;
        private Station?     station;
        private String?      stationConnection;
        private String?      emspConnection;

        private readonly List<String>               directories   = [];
        private readonly ConcurrentBag<DNSClient>   resolvers     = [];

        /// <summary>
        /// The actions of the requests that reached the CSMS, as they came.
        /// </summary>
        private readonly ConcurrentQueue<String>    atTheCSMS     = new ();

        /// <summary>
        /// The real-time authorizations that reached the EMSP: the card, who
        /// asked and of whom.
        /// </summary>
        private readonly ConcurrentQueue<(String UID, String? From, String? To)>  atTheEMSP  = new ();

        /// <summary>
        /// What the EMSP says of a card at the moment it is used, beside what
        /// it pushed: a card it blocks now.
        /// </summary>
        private readonly ConcurrentDictionary<String, AllowedType>  theEMSPSays  = new ();

        /// <summary>
        /// The frames that reached the CSMS, by the subprotocol of their
        /// connection: CBOR, and JSON.
        /// </summary>
        private readonly ConcurrentQueue<String>    cborAtTheCSMS  = new ();
        private readonly ConcurrentQueue<String>    jsonAtTheCSMS  = new ();

        #endregion

        #region How the lines are spoken

        /// <summary>
        /// The encoding both lines speak: "json" or "cbor".
        /// </summary>
        protected abstract String  Encoding { get; }

        /// <summary>
        /// Whether both lines speak CBOR.
        /// </summary>
        protected Boolean  IsCBOR
            => Encoding == "cbor";

        /// <summary>
        /// The subprotocol of OCPP 2.1 in the encoding of the lines: "ocpp2.1"
        /// or "ocpp2.1cbor".
        /// </summary>
        protected String  OCPPSubprotocol
            => IsCBOR ? "ocpp2.1cbor" : "ocpp2.1";

        /// <summary>
        /// The subprotocol of OCPI 2.3.0 in the encoding of the lines:
        /// "ocpi2.3.0" or "ocpi2.3.0cbor" - which is also how the CSMS says it
        /// asked the EMSP.
        /// </summary>
        protected String  OCPISubprotocol
            => IsCBOR
                   ? OCPIWireNames.CBOROf       (OCPIVersion)
                   : OCPIWireNames.SubprotocolOf(OCPIVersion);

        /// <summary>
        /// Whether the CSMS has an SSH server, which takes OCPP and OCPI over
        /// SSH beside its station port.
        /// </summary>
        protected virtual  Boolean CSMSServesSSH
            => false;

        /// <summary>
        /// How the station port of the CSMS lets a client sign in: with HTTP
        /// authentication without TLS - security profile 1 - where the variant
        /// says nothing else.
        /// </summary>
        protected virtual  String  StationPortSignIn
            => "httpAuthWithoutTLS";

        /// <summary>
        /// Where a node connects to, and what it signs in with: the URL, the
        /// credentials of its store - if any -, the TLS identity of its
        /// certificate store it shows as a client certificate - if any -, and
        /// the host key it pins - if any.
        /// </summary>
        protected sealed record WayIn(URL      URL,
                                      String?  Credentials  = null,
                                      String?  Certificate  = null,
                                      String?  SshHostKey   = null);

        /// <summary>
        /// What is put into the directory of the CSMS, of the EMSP or of the
        /// station before it is built: nothing - each makes its keys itself.
        /// </summary>
        /// <param name="Directory">The directory the node's configuration file is in.</param>
        protected virtual Task BeforeTheCSMSIsBuilt   (String Directory) => Task.CompletedTask;

        /// <inheritdoc cref="BeforeTheCSMSIsBuilt(String)"/>
        protected virtual Task BeforeTheEMSPIsBuilt   (String Directory) => Task.CompletedTask;

        /// <inheritdoc cref="BeforeTheCSMSIsBuilt(String)"/>
        protected virtual Task BeforeTheStationIsBuilt(String Directory) => Task.CompletedTask;

        /// <summary>
        /// Where the station connects to under its login at the CSMS, and what
        /// it signs in with.
        /// </summary>
        /// <param name="NewStation">The station, built and not started.</param>
        /// <param name="Login">The login the station signs in under.</param>
        protected abstract WayIn TheStationsWayIn(Station  NewStation,
                                                  User_Id  Login);

        /// <summary>
        /// Where the EMSP connects to under its login at the CSMS, and what it
        /// signs in with. The CSMS writes the URL down as well.
        /// </summary>
        /// <param name="Login">The login the EMSP signs in under: its party, "DE-GDF".</param>
        protected abstract WayIn TheEMSPsWayIn(User_Id Login);

        /// <summary>
        /// What is left once the station, the CSMS and the EMSP are stopped and
        /// their directories are gone: nothing.
        /// </summary>
        protected virtual void AfterEverythingStopped()
        { }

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

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task TheCSMS_TheEMSP_AndAStation()
        {

            var directory = TestParties.TemporaryDirectory("csms-realtime");
            directories.Add(directory);

            System.IO.Directory.CreateDirectory(directory);

            await BeforeTheCSMSIsBuilt(directory);

            csms = await TestPorts.StartedOnFreshPorts(() => NewCSMS(directory));

            csms.Node.OCPP.IN.OnJSONRequestMessageReceived += (timestamp, sender, connection, request, cancellationToken) => {
                atTheCSMS.Enqueue(request.Action);
                return Task.CompletedTask;
            };

            await AnEMSPIsPeered();
            await TheEMSPConnects();
            await TheStationStandsAtALocation();

            station = await AStationAtTheCSMS();

        }

        [TearDown]
        public async Task StopEverything()
        {

            if (station is not null)
                await station.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            if (emsp is not null)
                await emsp.DisposeAsync();

            foreach (var resolver in resolvers)
                resolver.Dispose();

            foreach (var directory in directories)
                TestParties.Remove(directory);

            station            = null;
            stationConnection  = null;
            emspConnection     = null;
            csms               = null;
            emsp               = null;

            AfterEverythingStopped();

            directories.Clear();
            resolvers.  Clear();
            atTheCSMS.  Clear();
            atTheEMSP.  Clear();
            theEMSPSays.Clear();
            cborAtTheCSMS.Clear();
            jsonAtTheCSMS.Clear();

        }

        #endregion


        #region (private) The CSMS

        protected Management CSMS
            => csms ?? throw new InvalidOperationException("No CSMS is running.");

        private DNSClient Resolver()
        {

            var resolver = new DNSClient([
                               new DNSServerConfig(IPv4Address.Parse("192.0.2.53"),   IPPort.DNS),
                               new DNSServerConfig(IPv6Address.Parse("2001:db8::53"), IPPort.DNS)
                           ]);

            resolvers.Add(resolver);

            return resolver;

        }

        /// <summary>
        /// A CSMS that is a charge point operator on OCPI 2.3.0, with its
        /// station port letting in what the variant says - and, where the
        /// variant wants it, an SSH server that takes OCPP and OCPI.
        /// </summary>
        private Management NewCSMS(String Directory)
        {

            var configFile = Path.Combine(Directory, "configuration.json");

            File.WriteAllText(configFile, JSONObject.Create(

                      new JProperty("nts",              TestParties.NoTimeServers),

                      new JProperty("webSocketServer",  new JObject(
                          new JProperty("enabled",               true),
                          new JProperty("address",               "127.0.0.1"),
                          new JProperty("port",                  TestPorts.Free().ToUInt16()),
                          new JProperty("clientAuthentication",  new JArray(StationPortSignIn)),
                          new JProperty("reachableAs",           new JArray("127.0.0.1")),
                          new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp2.0.1", "ocpp2.1cbor")),
                          new JProperty("ssh",                   new JObject(
                              new JProperty("enabled",           CSMSServesSSH)
                          ))
                      )),

                  CSMSServesSSH
                      ? new JProperty("ssh",              new JObject(
                            new JProperty("enabled",               true),
                            new JProperty("port",                  TestPorts.Free().ToUInt16())
                        ))
                      : null,

                      new JProperty("ocpi",             new JObject(
                          new JProperty("countryCode",     "DE"),
                          new JProperty("partyId",         "GEF"),
                          new JProperty("name",            "GraphDefined CPO"),
                          new JProperty("versions",        new JArray(OCPIVersion)),
                          new JProperty("remoteNetworks",  new JArray("127.0.0.0/8 => ALLOW", "::1 => ALLOW")),
                          TheTransports.Properties()
                      ))

                  ).ToString());

            return new Management(
                       DNSClient:       Resolver(),
                       HTTPPort:        TestPorts.Free(),
                       AccountsPath:    Path.Combine(Directory, "accounts"),
                       ConfigFile:      new WWCPConfigFile(configFile),
                       LogToConsole:    false,
                       BridgeDebugLog:  false
                   );

        }

        #endregion

        #region (private) The EMSP

        protected EMSP.EMSP TheEMSP
            => emsp ?? throw new InvalidOperationException("No EMSP is running.");

        /// <summary>
        /// A real EMSP, peered with the CSMS - and listened to: every real-time
        /// authorization that reaches it is written down, and a card it blocks
        /// at the moment of use is blocked by its filter.
        /// </summary>
        private async Task AnEMSPIsPeered()
        {

            var directory = TestParties.TemporaryDirectory("emsp-realtime");
            directories.Add(directory);

            System.IO.Directory.CreateDirectory(directory);

            await BeforeTheEMSPIsBuilt(directory);

            emsp = TestParties.NewEMSP(directory, Versions: [ OCPIVersion ], OCPI: TheTransports);

            await emsp.Start();

            var emspAPI = emsp.OCPIVersions.OfType<EMSPv2_3_0>().Single().EMSPAPI;

            emspAPI.OnPostTokenRequest        += (timestamp, sender, eventTrackingId, fromCountryCode, fromPartyId, toCountryCode, toPartyId, tokenId, tokenType, locationReference, cancellationToken) => {
                atTheEMSP.Enqueue((tokenId.ToString(),
                                   fromCountryCode.HasValue && fromPartyId.HasValue ? Party_Idv3.From(fromCountryCode.Value, fromPartyId.Value).ToString() : null,
                                   toCountryCode.  HasValue && toPartyId.  HasValue ? Party_Idv3.From(toCountryCode.  Value, toPartyId.  Value).ToString() : null));
                return Task.CompletedTask;
            };

            emspAPI.OnLocalTokenAuthorization += (from, to, tokenStatus, locationReference, cancellationToken)
                                                     => Task.FromResult<AllowedType?>(theEMSPSays.TryGetValue(tokenStatus.Token.Id.ToString(), out var allowed) ? allowed : null);

            // Some tests are of the line alone: see ACS_2_CSMS_2_EMSP.Telling.cs.
            if (IsLineAlone)
            {
                await PartnersByName();
                return;
            }

            var atTheEMSPSide  = await emsp.AddRemotePartyAsync(new JObject(
                                            new JProperty("version",      OCPIVersion),
                                            new JProperty("countryCode",  CSMS.PartyId.CountryCode.ToString()),
                                            new JProperty("partyId",      CSMS.PartyId.PartyId.    ToString()),
                                            new JProperty("role",         "CPO"),
                                            new JProperty("name",         CSMS.BusinessDetails.Name)
                                        ));

            Assert.That(atTheEMSPSide.Success, Is.True, $"The EMSP would not take the operator as a partner: {atTheEMSPSide.Message}");

            var atTheCSMSSide  = await CSMS.AddRemotePartyAsync(new JObject(
                                            new JProperty("version",      OCPIVersion),
                                            new JProperty("countryCode",  emsp.PartyId.CountryCode.ToString()),
                                            new JProperty("partyId",      emsp.PartyId.PartyId.    ToString()),
                                            new JProperty("role",         "EMSP"),
                                            new JProperty("name",         emsp.BusinessDetails.Name),
                                            new JProperty("theirToken",   atTheEMSPSide.Data!.Value<String>("ourToken")),
                                            new JProperty("versionsURL",  emsp.OCPIVersionsURL.ToString())
                                        ));

            Assert.That(atTheCSMSSide.Success, Is.True, $"The operator would not take the EMSP as a partner: {atTheCSMSSide.Message}");

            var partner     = CSMS.OCPIVersions.
                                   SelectMany(version => version.RemoteParties).
                                   First     (party   => party.PartyId == emsp.PartyId.PartyId);

            var registered  = await CSMS.RegisterRemotePartyAsync(OCPIVersion, partner.Id.ToString());

            // Over a WebSocket or SSH alone: there is nothing to register.
            if (TheTransports.Value<String>("transport") == "websocketOrSSH")
            {
                Assert.That(registered.Success, Is.False, "The operator registered over HTTPS, which it is not to use.");
                Assert.That(registered.Message, Does.Contain("over a WebSocket or SSH alone"));
                return;
            }

            Assert.That(registered.Success, Is.True, $"The operator could not register with the EMSP: {registered.Message}{Story()}");

        }

        /// <summary>
        /// The EMSP issues a card that it wants to be asked about - and the
        /// operator knows of it, because the EMSP sent it there over OCPI.
        /// </summary>
        protected async Task TheEMSPIssues(String UID, String Whitelist)
        {

            var issued = await TheEMSP.AddTokenAsync(new JObject(
                                           new JProperty("version",    OCPIVersion),
                                           new JProperty("uid",        UID),
                                           new JProperty("type",       "RFID"),
                                           new JProperty("whitelist",  Whitelist)
                                       ));

            Assert.That(issued.Success, Is.True, $"The EMSP would not issue the card: {issued.Message}");

            await Until(() => CSMS.OCPIVersions.SelectMany(version => version.Tokens).
                                                Any(token => token.Value<String>("uid")       == UID &&
                                                             token.Value<String>("whitelist") == Whitelist),
                        $"The card {UID} the EMSP issued reaching the operator");

        }

        /// <summary>
        /// The EMSP connects to the CSMS over OCPI 2.3.0 in the encoding of the
        /// lines, under the login "DE-GDF" - and the CSMS writes it down as an
        /// EMSP that connects to it.
        /// </summary>
        private async Task TheEMSPConnects()
        {

            ListenToTheCSMS();

            var login                           = User_Id.Parse($"{TheEMSP.PartyId.CountryCode}-{TheEMSP.PartyId.PartyId}");
            var wayIn = TheEMSPsWayIn(login);

            // The CSMS: the EMSP, written down as one that connects to it.
            Assert.That(CSMS.Connections.TryAddConnection(I18NString.Create("The EMSP, connecting"),
                                                          wayIn.URL,
                                                          "EMSP",
                                                          true,
                                                          null,
                                                          null,
                                                          out var inbound,
                                                          out var error,
                                                          Inbound:       true,
                                                          OCPIVersion:   OCPIVersion),
                        Is.True, error);

            // The EMSP: the connection to the CSMS, a CPO, in the encoding of the lines.
            Assert.That(TheEMSP.Connections.TryAddConnection(I18NString.Create($"The CSMS, over {Encoding.ToUpperInvariant()}"),
                                                             wayIn.URL,
                                                             "CPO",
                                                             true,
                                                             wayIn.Credentials,
                                                             wayIn.Certificate,
                                                             out emspConnection,
                                                             out error,
                                                             SshHostKey:    wayIn.SshHostKey,
                                                             Encoding:      Encoding,
                                                             OCPIVersion:   OCPIVersion),
                        Is.True, error);

            await Until(() => TheEMSP.ConnectionStates.TryGetValue(emspConnection!, out var state) && state.Status == ConnectionStatus.Connected,
                        $"The EMSP connecting to the CSMS over OCPI in {Encoding.ToUpperInvariant()}");

            await Until(() => CSMS.ConnectionStates.TryGetValue(inbound!, out var state) && state.Status == ConnectionStatus.Connected,
                        "The CSMS letting the EMSP in");

        }

        /// <summary>
        /// The operator publishes a location, at which the station stands: the
        /// EVSEs of the station become the EVSEs of the location as the station
        /// says how they stand.
        /// </summary>
        private async Task TheStationStandsAtALocation()
        {

            var published = await CSMS.AddLocationAsync(new JObject(
                                          new JProperty("version",     OCPIVersion),
                                          new JProperty("id",          TheLocation),
                                          new JProperty("name",        "Am Ladepark"),
                                          new JProperty("address",     "Ladestraße 1"),
                                          new JProperty("city",        "Jena"),
                                          new JProperty("postalCode",  "07743"),
                                          new JProperty("country",     "DEU"),
                                          new JProperty("latitude",    50.9),
                                          new JProperty("longitude",   11.6),
                                          new JProperty("timeZone",    "Europe/Berlin"),
                                          new JProperty("stations",    new JArray(StationLogin.ToString()))
                                      ));

            Assert.That(published.Success, Is.True, $"The operator would not publish the location: {published.Message}");

        }

        /// <summary>
        /// The EVSEs of the station, as the EMSP knows them: those of the
        /// operator's location.
        /// </summary>
        protected IEnumerable<JObject> TheEMSPsEVSEs()

            => TheEMSP.OCPIVersions.
                       SelectMany(version  => version.Locations).
                       Where     (location => location.Value<String>("id") == TheLocation).
                       SelectMany(location => location["evses"]?.OfType<JObject>() ?? []);

        /// <summary>
        /// The EMSP's connection to the CSMS.
        /// </summary>
        protected String TheEMSPsConnection
            => emspConnection ?? throw new InvalidOperationException("The EMSP is not connected.");

        /// <summary>
        /// Whether the CSMS says it asked the EMSP about the card over the line
        /// of OCPI, in the encoding of the lines.
        /// </summary>
        protected Boolean AskedOverTheLine(String UID)

            => CSMS.Log.Recent(200).Any(entry => entry.Message.Contains($"{UID[^4..]} was asked of DE*GDF in real time (OCPI {OCPIVersion} over {OCPISubprotocol})"));

        /// <summary>
        /// How often the EMSP was asked about the card.
        /// </summary>
        protected Int32 AskedAtTheEMSP(String UID)
            => atTheEMSP.Count(asked => asked.UID == UID);

        #endregion

        #region (private) The station

        /// <summary>
        /// A station that signs in to the CSMS the way the variant says,
        /// started, connected and accepted.
        /// </summary>
        private async Task<Station> AStationAtTheCSMS()
        {

            var directory = TestParties.TemporaryDirectory("cs-realtime");
            directories.Add(directory);

            System.IO.Directory.CreateDirectory(directory);

            await BeforeTheStationIsBuilt(directory);

            String? connection = null;

            var started = await TestPorts.StartedOnFreshPorts(() => {

                var configFile = Path.Combine(directory, "configuration.json");

                if (!File.Exists(configFile))
                    File.WriteAllText(configFile, new JObject(new JProperty("nts", TestParties.NoTimeServers)).ToString());

                var newStation = new Station(
                                     DNSClient:       Resolver(),
                                     HTTPPort:        TestPorts.Free(),
                                     NoKiosk:         true,
                                     AccountsPath:    Path.Combine(directory, "accounts"),
                                     ConfigFile:      new WWCPConfigFile(configFile),
                                     LogToConsole:    false,
                                     BridgeDebugLog:  false
                                 );

                // A second attempt reads the connection the first one wrote.
                if (connection is null)
                {

                    var wayIn = TheStationsWayIn(newStation, StationLogin);

                    Assert.That(newStation.Connections.TryAddConnection(I18NString.Create("The CSMS"),
                                                                        wayIn.URL,
                                                                        "csms",
                                                                        true,
                                                                        wayIn.Credentials,
                                                                        wayIn.Certificate,
                                                                        out connection,
                                                                        out var addError,
                                                                        SshHostKey:  wayIn.SshHostKey,
                                                                        Encoding:    Encoding),
                                Is.True, addError);

                }

                return newStation;

            });

            station            = started;
            stationConnection  = connection;

            await Until(() => started.ConnectionStates.TryGetValue(connection!, out var state) && state.Status == ConnectionStatus.Connected,
                        "The station connecting to the CSMS");

            // Sent by no node by itself: asked for, as after a reboot.
            _ = started.SendBootNotifications();

            await Until(() => started.RegistrationJSON()["2.1"]?["state"]?.Value<String>() == "Accepted",
                        "The station being accepted by the CSMS");

            return started;

        }

        protected Station TheStation
            => station ?? throw new InvalidOperationException("No station is running.");

        /// <summary>
        /// The station's connection to the CSMS.
        /// </summary>
        protected String TheStationsConnection
            => stationConnection ?? throw new InvalidOperationException("The station is not connected.");

        #endregion

        #region (protected) Until(Condition, What) / Story()

        protected async Task Until(Func<Boolean> Condition, String What)
        {

            var until = DateTimeOffset.UtcNow + Patience;

            while (!Condition())
            {

                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within {Patience.TotalSeconds:F0} s.{Story()}");

                await Task.Delay(25);

            }

        }

        protected String Story()

            => String.Join(
                   Environment.NewLine,
                   new[] { "", "What was said:" }.
                       Concat(new (String Who, WWCPNode? Node)[] { ("CSMS", csms), ("EMSP", emsp), ("CS", station) }.
                                  SelectMany(speaker => speaker.Node?.Log.Recent(100).Select(entry => $"  {speaker.Who,-4} {entry.Timestamp:HH:mm:ss.fff} [{entry.LevelName}] {entry.Message}") ?? []))
               );

        #endregion


        #region ACardItsEMSPWantsToBeAskedAbout_IsAskedOfTheEMSP_AndCharges()

        /// <summary>
        /// A card the EMSP decides on whenever it is used (whitelist NEVER): the
        /// station's Authorize reaches the CSMS, the CSMS asks the EMSP over
        /// OCPI - as the operator, of the EMSP -, the EMSP allows it, and the
        /// session starts. Without the EMSP's answer the CSMS would not know.
        /// </summary>
        [Test]
        public async Task ACardItsEMSPWantsToBeAskedAbout_IsAskedOfTheEMSP_AndCharges()
        {

            await TheEMSPIssues(AskedCard, "NEVER");

            var (started, _, error) = await TheStation.StartLocally(null, AskedCard);

            Assert.That(started, Is.Not.Null, $"The card its EMSP allows did not start a session: {error}{Story()}");

            var asked = atTheEMSP.Where(asked => asked.UID == AskedCard).ToArray();

            Assert.Multiple(() => {

                Assert.That(started!.Value<Boolean>("started"),                 Is.True);
                Assert.That(atTheCSMS.Count(action => action == "Authorize"),  Is.EqualTo(1), $"The CSMS was not asked about the card once.{Story()}");
                Assert.That(asked,                                              Has.Length.EqualTo(1), $"The EMSP was not asked about the card once.{Story()}");

                Assert.That(asked[0].From,  Is.EqualTo(CSMS.PartyId.ToString()),     "The EMSP was not asked by the operator.");
                Assert.That(asked[0].To,    Is.EqualTo(TheEMSP.PartyId.ToString()),  "The EMSP was not asked as itself.");

                Assert.That(AskedOverTheLine(AskedCard), Is.True, $"The CSMS did not say it asked the EMSP over {OCPISubprotocol}.{Story()}");

            });

        }

        #endregion

        #region ACardItsEMSPBlocksNow_IsRefusedAtTheStation()

        /// <summary>
        /// A card the EMSP pushed as allowed, and blocks at the moment it is
        /// used: what the operator was told says it may charge, and what the
        /// EMSP says now is what the station is told - Blocked.
        /// </summary>
        [Test]
        public async Task ACardItsEMSPBlocksNow_IsRefusedAtTheStation()
        {

            await TheEMSPIssues(BlockedCard, "NEVER");

            theEMSPSays[BlockedCard] = AllowedType.BLOCKED;

            var (started, refusal, error) = await TheStation.StartLocally(null, BlockedCard);

            Assert.Multiple(() => {
                Assert.That(started,                      Is.Null,                                  $"A card its EMSP blocks started a session.{Story()}");
                Assert.That(refusal,                      Is.EqualTo(LocalAppRefusal.NotAuthorized));
                Assert.That(error,                        Does.Contain("Blocked"),                  $"The station was not told that the card is blocked.{Story()}");
                Assert.That(AskedAtTheEMSP(BlockedCard),  Is.EqualTo(1),                            $"The EMSP was not asked about the card once.{Story()}");
                Assert.That(AskedOverTheLine(BlockedCard), Is.True,                                  $"The CSMS did not say it asked the EMSP over {OCPISubprotocol}.{Story()}");
                Assert.That(TheStation.KioskJSON().ToString(), Does.Not.Contain("\"occupied\""),   "An outlet is taken after the card was turned away.");
            });

        }

        #endregion

        #region AnEMSPThatCannotBeAsked_DecidesNothing_ButWhatItAllowedOffline()

        /// <summary>
        /// The EMSP is gone. A card it decides on whenever it is used (NEVER)
        /// is not decided on without it: Unknown. A card it wants to be asked
        /// about only where it can be (ALLOWED_OFFLINE) charges by what it
        /// pushed. Both were tried.
        /// </summary>
        [Test]
        public async Task AnEMSPThatCannotBeAsked_DecidesNothing_ButWhatItAllowedOffline()
        {

            await TheEMSPIssues(NeverCard,   "NEVER");
            await TheEMSPIssues(OfflineCard, "ALLOWED_OFFLINE");

            await TheEMSP.DisposeAsync();
            emsp = null;

            var (never, neverRefusal, neverError) = await TheStation.StartLocally(null, NeverCard);

            Assert.Multiple(() => {
                Assert.That(never,          Is.Null,                                  $"A card its EMSP decides on started a session without the EMSP.{Story()}");
                Assert.That(neverRefusal,   Is.EqualTo(LocalAppRefusal.NotAuthorized));
                Assert.That(neverError,     Does.Contain("Unknown"));
            });

            var (offline, _, offlineError) = await TheStation.StartLocally(null, OfflineCard);

            Assert.That(offline, Is.Not.Null, $"A card its EMSP allows while it cannot be asked did not start a session: {offlineError}{Story()}");

            Assert.Multiple(() => {
                Assert.That(atTheCSMS.Count(action => action == "Authorize"),  Is.EqualTo(2), "The CSMS was not asked about both cards.");
                Assert.That(CSMS.Log.Recent(100).Count(entry => entry.Message.Contains("could not be asked of DE*GDF in real time")), Is.EqualTo(2),
                            $"The CSMS did not try to ask the EMSP about both cards.{Story()}");
            });

        }

        #endregion


        #region AnEVSEsStatus_ReachesTheEMSP_OverTheLine()

        /// <summary>
        /// The station says how its EVSEs stand - OCPP StatusNotification - and
        /// the EMSP comes to know them as the EVSEs of the operator's location:
        /// the location over the line - PutLocation -, AVAILABLE. A session at
        /// one of them, and the station says it is Occupied: the EMSP is told
        /// it is CHARGING - PatchEVSE over the line.
        /// </summary>
        [Test]
        public async Task AnEVSEsStatus_ReachesTheEMSP_OverTheLine()
        {

            await Until(() => TheEMSPsEVSEs().Any() &&
                              TheEMSPsEVSEs().All(evse => evse.Value<String>("status") == "AVAILABLE"),
                        "The EMSP knowing the EVSEs of the station, AVAILABLE");

            Assert.That(TheEMSPsEVSEs().Select(evse => evse.Value<String>("uid")),
                        Has.All.StartWith($"{StationLogin}-"),
                        "The EVSEs at the EMSP are not those of the station.");

            await TheEMSPIssues(AskedCard, "NEVER");

            var (started, _, error) = await TheStation.StartLocally(null, AskedCard);

            Assert.That(started, Is.Not.Null, $"The card did not start a session: {error}{Story()}");

            await Until(() => TheEMSPsEVSEs().Count(evse => evse.Value<String>("status") == "CHARGING") == 1,
                        "The EMSP being told that one EVSE is CHARGING");

            var charging = TheEMSPsEVSEs().Single(evse => evse.Value<String>("status") == "CHARGING").Value<String>("uid");

            Assert.Multiple(() => {

                Assert.That(CSMS.Log.Recent(300).Select(entry => entry.Message),
                            Has.Some.Contains($"The location '{TheLocation}' was sent to ").And.Contains($" over {OCPISubprotocol} on OCPI {OCPIVersion}."),
                            $"The CSMS did not say it sent the location over {OCPISubprotocol}.{Story()}");

                Assert.That(CSMS.Log.Recent(300).Select(entry => entry.Message),
                            Has.Some.Contains($"The status of the EVSE '{charging}' at '{TheLocation}' was sent to ").And.Contains($" over {OCPISubprotocol} on OCPI {OCPIVersion}."),
                            $"The CSMS did not say it sent the status over {OCPISubprotocol}.{Story()}");

                Assert.That(CSMS.Log.Recent(300).Select(entry => entry.Message),
                            Has.None.Contains(" over HTTP on OCPI"),
                            $"The CSMS sent something to the EMSP over HTTP.{Story()}");

            });

        }

        #endregion

        #region TheEMSPUnlocksAConnector_TheStationIsAsked_AndTheResultComesBack()

        /// <summary>
        /// The EMSP sends the OCPI command UNLOCK_CONNECTOR over its line, the
        /// CSMS accepts it and asks the station by OCPP UnlockConnector, the
        /// station unlocks it - and the CommandResult, ACCEPTED, comes back to
        /// the EMSP over its line.
        /// </summary>
        [Test]
        public async Task TheEMSPUnlocksAConnector_TheStationIsAsked_AndTheResultComesBack()
        {

            await Until(() => TheEMSPsEVSEs().Any(),
                        "The EMSP knowing the EVSEs of the station");

            var evse       = TheEMSPsEVSEs().First();
            var evseUId    = evse.Value<String>("uid")!;
            var connector  = evse["connectors"]!.First!.Value<String>("id")!;

            var version    = TheEMSP.OCPIVersions.Single(version => version.Label == OCPIVersion);
            var operator_  = version.RemoteParties.First(party => party.PartyId == CSMS.PartyId.PartyId);
            var commandId  = $"unlock-{Guid.NewGuid():N}";

            var answer     = await version.UnlockConnector(operator_.Id, TheLocation, evseUId, connector, commandId);

            Assert.That(answer.Accepted, Is.True, $"The operator did not accept the unlock: {answer.Message}{Story()}");
            Assert.That(answer.Message,  Does.Contain($"over {OCPISubprotocol}"), "The unlock was not sent over the line.");

            JObject? result = null;

            await Until(() => version.TryGetCommandResult(commandId, out result),
                        "The CommandResult of the unlock reaching the EMSP");

            Assert.Multiple(() => {

                Assert.That(result!.Value<String>("result"), Is.EqualTo("ACCEPTED"), $"The connector was not unlocked: {result}{Story()}");

                Assert.That(CSMS.Log.Recent(300).Select(entry => entry.Message),
                            Has.Some.Contains($"asked to unlock the connector '{connector}' of the EVSE '{evseUId}' at '{TheLocation}' (OCPI {OCPIVersion}), and is told ACCEPTED: the station '{StationLogin}' answered Unlocked"),
                            $"The CSMS did not say the station unlocked the connector.{Story()}");

            });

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
            var spoken   = IsCBOR ? cborAtTheCSMS : jsonAtTheCSMS;
            var other    = IsCBOR ? jsonAtTheCSMS : cborAtTheCSMS;

            Assert.Multiple(() => {

                Assert.That(TheStation.SubprotocolInUseOf(TheStation.Connections.Connections.First(connection => connection.Id == TheStationsConnection)),
                            Is.EqualTo(OCPPSubprotocol), $"The station did not agree on OCPP 2.1 in {encoding}.");

                Assert.That(TheEMSP.SubprotocolInUseOf(TheEMSP.Connections.Connections.First(connection => connection.Id == TheEMSPsConnection)),
                            Is.EqualTo(OCPISubprotocol), $"The EMSP did not agree on OCPI {OCPIVersion} in {encoding}.");

                Assert.That(spoken.Count(subprotocol => subprotocol == OCPPSubprotocol), Is.GreaterThan(0), $"No {encoding} of OCPP reached the CSMS.{Story()}");
                Assert.That(spoken.Count(subprotocol => subprotocol == OCPISubprotocol), Is.GreaterThan(0), $"No {encoding} of OCPI reached the CSMS - the EMSP's answer.{Story()}");
                Assert.That(other,                                                       Is.Empty,          $"{(IsCBOR ? "JSON" : "CBOR")} reached the CSMS.");

                Assert.That(AskedOverTheLine(AskedCard), Is.True,        $"The CSMS did not say it asked the EMSP over {OCPISubprotocol}.{Story()}");
                Assert.That(AskedAtTheEMSP(AskedCard),   Is.EqualTo(1),  $"The EMSP was not asked about the card once.{Story()}");

            });

        }

        #endregion

    }

}
