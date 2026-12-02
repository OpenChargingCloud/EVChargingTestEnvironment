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
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.Configuration;

using cloud.charging.open.ChargingStation;

using WWCPNode    = cloud.charging.open.protocols.WWCP.Node.WWCPNode;
using Management  = cloud.charging.open.CSMS.CSMS;
using Station     = cloud.charging.open.ChargingStation.ChargingStation;
using EMSPv2_2_1  = cloud.charging.open.EMSP.OCPI.OCPIv2_2_1;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// A card at a real charging station, decided on by the EMSP whose card it
    /// is, at the moment it is shown: the station sends an OCPP Authorize to its
    /// CSMS, the CSMS turns it into an OCPI real-time authorization - a POST to
    /// {uid}/authorize of the EMSP's tokens module -, and the EMSP's answer is
    /// the station's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The EMSP says with each token whether it wants to be asked: the
    /// whitelist of the token. NEVER is always asked, and nothing is decided
    /// without the EMSP; ALLOWED_OFFLINE is asked whenever the EMSP can be,
    /// and decided by what it pushed where it cannot. AuthorizeTests has the
    /// cards that are decided on by what was pushed, and are not asked of
    /// anybody.
    /// </para>
    /// <para>
    /// Everything is real: the station, the CSMS and the EMSP are the three
    /// programs, peered over OCPI 2.2.1 as RoamingPeeringTests peers them, and
    /// the station signs in to the CSMS with a password. What the EMSP decides
    /// at the moment of use is said by a filter on its authorizations, the
    /// library's OnLocalTokenAuthorization, as the EMSP's own charging tickets
    /// say it.
    /// </para>
    /// <para>
    /// Here the station speaks JSON, and the CSMS asks the EMSP over HTTP.
    /// CS_2_CSMS_2_EMSP_CBOR is the same over CBOR: the station's OCPP over a
    /// WebSocket, and the operator's question as an OCPI message over the
    /// WebSocket the EMSP connected over.
    /// </para>
    /// </remarks>
    [TestFixture]
    public class CS_2_CSMS_2_EMSP
    {

        #region Data

        protected const String  AskedCard      = "04A1A1A1A1A1A1";
        protected const String  BlockedCard    = "04B2B2B2B2B2B2";
        protected const String  NeverCard      = "04C3C3C3C3C3C3";
        protected const String  OfflineCard    = "04D4D4D4D4D4D4";

        protected const String  ThePassword    = "a-password-long-enough-for-ocpp";

        private static readonly User_Id   StationLogin  = User_Id.Parse("cs001");
        private static readonly TimeSpan  Patience      = TimeSpan.FromSeconds(30);

        private Management?  csms;
        private EMSP.EMSP?   emsp;
        private Station?     station;
        private String?      stationConnection;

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
        private readonly ConcurrentQueue<(String UID, Party_Idv3? From, Party_Idv3? To)>  atTheEMSP  = new ();

        /// <summary>
        /// What the EMSP says of a card at the moment it is used, beside what
        /// it pushed: a card it blocks now.
        /// </summary>
        private readonly ConcurrentDictionary<String, AllowedType>  theEMSPSays  = new ();

        #endregion

        #region How the lines are spoken

        /// <summary>
        /// What the station's OCPP is written in: "json" or "cbor".
        /// </summary>
        protected virtual String  StationEncoding
            => "json";

        /// <summary>
        /// How the CSMS asks the EMSP, as its log says it: "HTTP", or the
        /// subprotocol of the line of OCPI the EMSP connected over.
        /// </summary>
        protected virtual String  AskedOver
            => "HTTP";

        /// <summary>
        /// What comes after the EMSP is peered, before the station connects:
        /// nothing - the CSMS asks the EMSP over HTTP.
        /// </summary>
        protected virtual Task    AfterThePeering()
            => Task.CompletedTask;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task TheCSMS_TheEMSP_AndAStation()
        {

            var directory = TestParties.TemporaryDirectory("csms-realtime");
            directories.Add(directory);

            csms = await TestPorts.StartedOnFreshPorts(() => NewCSMS(directory));

            csms.Node.OCPP.IN.OnJSONRequestMessageReceived += (timestamp, sender, connection, request, cancellationToken) => {
                atTheCSMS.Enqueue(request.Action);
                return Task.CompletedTask;
            };

            await AnEMSPIsPeered();
            await AfterThePeering();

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
            csms               = null;
            emsp               = null;

            directories.Clear();
            resolvers.  Clear();
            atTheCSMS.  Clear();
            atTheEMSP.  Clear();
            theEMSPSays.Clear();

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
        /// A CSMS that is a charge point operator on OCPI 2.2.1, with its
        /// station port on security profile 1.
        /// </summary>
        private Management NewCSMS(String Directory)
        {

            System.IO.Directory.CreateDirectory(Directory);

            var configFile = Path.Combine(Directory, "configuration.json");

            File.WriteAllText(configFile, new JObject(
                new JProperty("nts",              TestParties.NoTimeServers),
                new JProperty("webSocketServer",  new JObject(
                    new JProperty("enabled",               true),
                    new JProperty("address",               "127.0.0.1"),
                    new JProperty("port",                  TestPorts.Free().ToUInt16()),
                    new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                    new JProperty("reachableAs",           new JArray("127.0.0.1")),
                    new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp2.0.1", "ocpp2.1cbor"))
                )),
                new JProperty("ocpi",             new JObject(
                    new JProperty("countryCode",     "DE"),
                    new JProperty("partyId",         "GEF"),
                    new JProperty("name",            "GraphDefined CPO"),
                    new JProperty("versions",        new JArray("2.2.1")),
                    new JProperty("remoteNetworks",  new JArray("127.0.0.0/8 => ALLOW", "::1 => ALLOW"))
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

            emsp = TestParties.NewEMSP(directory);

            await emsp.Start();

            var emspAPI = emsp.OCPIVersions.OfType<EMSPv2_2_1>().Single().EMSPAPI;

            emspAPI.OnPostTokenRequest        += (timestamp, sender, eventTrackingId, remotePartyId, from, to, tokenId, tokenType, locationReference, cancellationToken) => {
                atTheEMSP.Enqueue((tokenId.ToString(), from, to));
                return Task.CompletedTask;
            };

            emspAPI.OnLocalTokenAuthorization += (from, to, tokenStatus, locationReference, cancellationToken)
                                                     => Task.FromResult<AllowedType?>(theEMSPSays.TryGetValue(tokenStatus.Token.Id.ToString(), out var allowed) ? allowed : null);

            var atTheEMSPSide  = await emsp.AddRemotePartyAsync(new JObject(
                                            new JProperty("version",      "2.2.1"),
                                            new JProperty("countryCode",  CSMS.PartyId.CountryCode.ToString()),
                                            new JProperty("partyId",      CSMS.PartyId.PartyId.    ToString()),
                                            new JProperty("role",         "CPO"),
                                            new JProperty("name",         CSMS.BusinessDetails.Name)
                                        ));

            Assert.That(atTheEMSPSide.Success, Is.True, $"The EMSP would not take the operator as a partner: {atTheEMSPSide.Message}");

            var atTheCSMSSide  = await CSMS.AddRemotePartyAsync(new JObject(
                                            new JProperty("version",      "2.2.1"),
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

            var registered  = await CSMS.RegisterRemotePartyAsync("2.2.1", partner.Id.ToString());

            Assert.That(registered.Success, Is.True, $"The operator could not register with the EMSP: {registered.Message}{Story()}");

        }

        /// <summary>
        /// The EMSP issues a card that it wants to be asked about - and the
        /// operator knows of it, because the EMSP sent it there over OCPI.
        /// </summary>
        protected async Task TheEMSPIssues(String UID, String Whitelist)
        {

            var issued = await TheEMSP.AddTokenAsync(new JObject(
                                           new JProperty("version",    "2.2.1"),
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
        /// Whether the CSMS says it asked the EMSP about the card the way this
        /// test has it asked: over HTTP, or over the line of OCPI.
        /// </summary>
        protected Boolean AskedOverTheWay(String UID)

            => CSMS.Log.Recent(200).Any(entry => entry.Message.Contains($"{UID[^4..]} was asked of DE*GDF in real time (OCPI 2.2.1 over {AskedOver})"));

        /// <summary>
        /// How often the EMSP was asked about the card.
        /// </summary>
        protected Int32 AskedAtTheEMSP(String UID)
            => atTheEMSP.Count(asked => asked.UID == UID);

        #endregion

        #region (private) The station

        /// <summary>
        /// A station that signs in to the CSMS with a password, started,
        /// connected and accepted.
        /// </summary>
        private async Task<Station> AStationAtTheCSMS()
        {

            var directory = TestParties.TemporaryDirectory("cs-realtime");
            directories.Add(directory);

            Assert.That(CSMS.WebSocketLogins.TrySetPasswordAuthentication(StationLogin, ThePassword, null, I18NString.Create("tests"), out var error), Is.True, error);

            String? connection = null;

            var started = await TestPorts.StartedOnFreshPorts(() => {

                System.IO.Directory.CreateDirectory(directory);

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

                    Assert.That(newStation.Connections.TryAddPasswordAuthentication(StationLogin, ThePassword, I18NString.Create("The CSMS"), out var credentials, out var addError), Is.True, addError);

                    Assert.That(newStation.Connections.TryAddConnection(I18NString.Create("The CSMS"),
                                                                        URL.Parse($"ws://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value}"),
                                                                        "csms",
                                                                        true,
                                                                        credentials,
                                                                        null,
                                                                        out connection,
                                                                        out addError,
                                                                        Encoding: StationEncoding),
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

        #region (private) Until(Condition, What) / Story()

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

                Assert.That(asked[0].From?.ToString(),  Is.EqualTo(CSMS.PartyId.ToString()),     "The EMSP was not asked by the operator.");
                Assert.That(asked[0].To?.  ToString(),  Is.EqualTo(TheEMSP.PartyId.ToString()),  "The EMSP was not asked as itself.");

                Assert.That(AskedOverTheWay(AskedCard), Is.True, $"The CSMS did not say it asked the EMSP over {AskedOver}.{Story()}");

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
                Assert.That(started,                    Is.Null,                                  $"A card its EMSP blocks started a session.{Story()}");
                Assert.That(refusal,                    Is.EqualTo(LocalAppRefusal.NotAuthorized));
                Assert.That(error,                      Does.Contain("Blocked"),                  $"The station was not told that the card is blocked.{Story()}");
                Assert.That(AskedAtTheEMSP(BlockedCard), Is.EqualTo(1),                           $"The EMSP was not asked about the card once.{Story()}");
                Assert.That(AskedOverTheWay(BlockedCard), Is.True,                                $"The CSMS did not say it asked the EMSP over {AskedOver}.{Story()}");
                Assert.That(TheStation.KioskJSON().ToString(), Does.Not.Contain("\"occupied\""), "An outlet is taken after the card was turned away.");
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

    }

}
