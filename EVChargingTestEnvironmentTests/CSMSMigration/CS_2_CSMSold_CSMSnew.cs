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

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPPv2_1;
using cloud.charging.open.protocols.OCPPv2_1.CSMS;
using cloud.charging.open.protocols.OCPPv2_1.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;

using cloud.charging.open.TestEnvironment.Tests.Connections.HopByHop;

using Management  = cloud.charging.open.CSMS.CSMS;
using Station     = cloud.charging.open.ChargingStation.ChargingStation;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.CSMSMigration
{

    /// <summary>
    /// A charging station moves from one CSMS to another with two equal
    /// connections, as the white paper "CSMS Migration with EVQI Transport
    /// Extensions" has it in its chapter 2:
    /// <list type="number">
    ///   <item>the station connects to the old CSMS, the primary;</item>
    ///   <item>the old CSMS writes a new connection, which is kept and not used;</item>
    ///   <item>the old CSMS tests it, and is told every step;</item>
    ///   <item>the old CSMS enables it: the station has two valid CSMS connections, and stays with the old one;</item>
    ///   <item>the new CSMS reads the Device Model, and puts the old connection on demand - it takes over;</item>
    ///   <item>the new CSMS asks for the connections of the station, and closes the old one by its id.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// The CSMS of Open Charging Cloud speaks OCPP 2.1 alone, so the whole way
    /// is walked in OCPP 2.1. The keys of OCPP 1.6 and the messages of OCPP 1.6
    /// are tested in WWCP_OCPP.
    /// </remarks>
    [TestFixture]
    public class CS_2_CSMSold_CSMSnew : AEndToEndTests
    {

        #region Data

        private const  String  NewPeer   = "csms-new";

        private DNSClient?   dnsClient;
        private Station?     chargingStation;
        private Management?  csmsOld;
        private Management?  csmsNew;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task Start()
        {

            dnsClient        = new DNSClient(SearchForIPv6DNSServers: false);

            var csDirectory  = NewNodeDirectory("cs");

            chargingStation  = new Station(
                                   DNSClient:       dnsClient,
                                   HTTPPort:        TestPorts.Free(),
                                   NoKiosk:         true,
                                   AccountsPath:    csDirectory.Accounts,
                                   ConfigFile:      csDirectory.ConfigFile,
                                   LogToConsole:    false,
                                   BridgeDebugLog:  false
                               );

            await chargingStation.Start();

            csmsOld          = await ACSMS("csms-old");
            csmsNew          = await ACSMS("csms-new");

        }

        private async Task<Management> ACSMS(String Purpose)
        {

            // Both ways in, whichever the variant takes: the station port over
            // WebSockets, and the SSH server with the subsystem of OCPP.
            var directory  = NewNodeDirectory(
                                 Purpose,
                                 new JProperty("webSocketServer", new JObject(
                                     new JProperty("enabled",               true),
                                     new JProperty("address",               "127.0.0.1"),
                                     new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                     new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                     new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp2.0.1")),
                                     new JProperty("ssh",                   new JObject(new JProperty("enabled", true)))
                                 )),
                                 SSHServer()
                             );

            var csms       = new Management(
                                 DNSClient:       dnsClient,
                                 HTTPPort:        TestPorts.Free(),
                                 AccountsPath:    directory.Accounts,
                                 ConfigFile:      directory.ConfigFile,
                                 LogToConsole:    false,
                                 BridgeDebugLog:  false
                             );

            await csms.Start();

            return csms;

        }

        [TearDown]
        public async Task Stop()
        {

            foreach (var node in new protocols.WWCP.Node.WWCPNode?[] { chargingStation, csmsOld, csmsNew })
                if (node is not null)
                {
                    await node.Stop();
                    await node.DisposeAsync();
                }

        }

        #endregion


        #region Migration(OldOver, NewOver)

        /// <summary>
        /// The six steps of chapter 2 of the white paper, in OCPP 2.1, with
        /// passwords: the station connects to the old and to the new CSMS over a
        /// WebSocket or over SSH each - both the same way, and both mixed.
        /// </summary>
        /// <param name="OldOver">How the station connects to the old CSMS: "webSocket" or "ssh".</param>
        /// <param name="NewOver">How the station connects to the new CSMS: "webSocket" or "ssh".</param>
        [TestCase(webSocket, webSocket)]
        [TestCase(ssh,       ssh)]
        [TestCase(webSocket, ssh)]
        [TestCase(ssh,       webSocket)]
        public async Task Migration(String  OldOver,
                                    String  NewOver)
        {

            var station  = chargingStation!;
            var old      = csmsOld!;
            var @new     = csmsNew!;

            #region 1. The station connects to the old CSMS, and is accepted

            var login           = User_Id.Parse("cs-" + RandomExtensions.RandomString(8));
            var oldCredentials  = Credentials(station, old, login, authPassword, "The old CSMS");

            Assert.That(station.Connections.TryAddConnection(I18NString.Create($"The old CSMS, over {OldOver}"),
                                                             OldOver == ssh
                                                                 ? URL.Parse($"ssh://{login}@127.0.0.1:{old.SSHPort!.Value.ToUInt16()}")
                                                                 : URL.Parse($"ws://{login}@127.0.0.1:{old.OCPPServerSettings.TCPPort}"),
                                                             "CSMS",
                                                             true,
                                                             oldCredentials,
                                                             null,
                                                             out var oldConnection,
                                                             out var error,
                                                             SshHostKey: OldOver == ssh ? HostKeyOf(old) : null),
                        Is.True, error);

            await Until(() => StatusOf(station, oldConnection!) == ConnectionStatus.Connected, "The station connecting to the old CSMS", station, old);

            // Sent by no node by itself: asked for, as after a reboot - and so
            // sent over every connection that comes up from now on.
            _ = station.SendBootNotifications();

            await Until(() => RegistrationOf(station) == "Accepted", "The station being accepted by the old CSMS", station, old);

            var oldPeer = station.Connections.PeerOf(oldConnection!)!.Id;

            Assert.That(PrimaryOf(station), Is.EqualTo(oldPeer), "The old CSMS is not in charge of the station.");

            #endregion

            #region 2. The old CSMS writes the new connection: kept, not used

            // The new CSMS knows the station under an identity of its own.
            var newLogin     = User_Id.Parse("cs-new-" + RandomExtensions.RandomString(6));
            var newPassword  = RandomExtensions.RandomString(32);

            Assert.That(@new.WebSocketLogins.TrySetPasswordAuthentication(newLogin, newPassword, null, I18NString.Create("tests"), out error), Is.True, error);

            var written = await old.Node.SetVariables(
                                    SourceRouting.To(NetworkingNode_Id.Parse(login.ToString())),
                                    NewOver == ssh
                                        ? [
                                              PeerVariable(NewPeer, "Url",                $"ssh://127.0.0.1:{@new.SSHPort!.Value.ToUInt16()}"),
                                              PeerVariable(NewPeer, "HostKeyPins",        HostKeyOf(@new)),
                                              PeerVariable(NewPeer, "Identity",           newLogin.ToString()),
                                              PeerVariable(NewPeer, "BasicAuthPassword",  newPassword)
                                          ]
                                        : [
                                              PeerVariable(NewPeer, "Url",                $"ws://127.0.0.1:{@new.OCPPServerSettings.TCPPort}"),
                                              PeerVariable(NewPeer, "Identity",           newLogin.ToString()),
                                              PeerVariable(NewPeer, "BasicAuthPassword",  newPassword)
                                          ]
                                );

            Assert.That(written.SetVariableResults.Select(Said), Is.All.EqualTo("Accepted"), $"The new connection was not written.{Story(station, old)}");

            var newPeer = station.Connections.Peers.FirstOrDefault(peer => peer.Id == NewPeer);

            Assert.Multiple(() => {
                Assert.That(newPeer,           Is.Not.Null,                 "The station has no peer of the new CSMS.");
                Assert.That(newPeer?.Role,     Is.EqualTo(PeerRole.Successor));
                Assert.That(newPeer?.Enabled,  Is.False,                    "A peer written over OCPP is not enabled before somebody enables it.");
            });

            await Task.Delay(500);

            Assert.That(IsConnectedAt(@new, newLogin), Is.False, "The station connected to the new CSMS before it was enabled.");

            #endregion

            #region 3. The old CSMS tests it, and is told every step

            var test = await TestTheConnection(old, login, NewPeer);

            Assert.That(test.OK, Is.True, $"The test of the new connection failed: {test.Said}{Story(station, old, @new)}");
            Assert.That(test.Steps, Is.GreaterThan(3), "The test says too little of what happened.");
            Assert.That(test.Stages, Has.None.Null, $"A step was told without its stage: {test.Said}");
            Assert.That(test.Stages, Does.Contain("Connection").And.Contain("Handshake").And.Contain("Probe").And.Contain("Close"),
                        $"The test was not told stage by stage: {test.Said}");
            Assert.That(test.FailedAt, Is.Null, "A test that got through was told to have ended at a stage.");

            // A test leaves nothing behind.
            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.That(IsConnectedAt(@new, newLogin), Is.False, "The test left a connection to the new CSMS behind.");

            #endregion

            #region 4. The old CSMS enables it: two valid connections, the old one in charge

            var enabled = await old.Node.SetVariables(
                                    SourceRouting.To(NetworkingNode_Id.Parse(login.ToString())),
                                    [ PeerVariable(NewPeer, "Enabled", "true") ]
                                );

            Assert.That(enabled.SetVariableResults.Select(Said), Is.All.EqualTo("Accepted"), $"The new connection was not enabled.{Story(station, old)}");

            await Until(() => IsConnectedAt(@new, newLogin),                         "The station connecting to the new CSMS",          station, old, @new);
            await Until(() => RegistrationAt(station, NewPeer) == "Accepted",        "The station being accepted by the new CSMS",      station, old, @new);

            Assert.Multiple(() => {
                Assert.That(IsConnectedAt(old, login), Is.True,          "The old connection is gone.");
                Assert.That(PrimaryOf(station),        Is.EqualTo(oldPeer), "The old CSMS is no longer in charge, while nobody took over.");
            });

            // From here on, neither line may drop until somebody closes one: the
            // test of step 3 went away, and is the last that may have.
            var newDrops = DropsOf(@new, newLogin);

            Assert.That(DropsOf(old, login), Is.Zero, $"The old connection dropped before anybody closed it.{Story(station, old)}");

            // How an enabled peer is reached is read-only: another way to it is
            // another peer, migrated to.
            var rewrite = await old.Node.SetVariables(
                                    SourceRouting.To(NetworkingNode_Id.Parse(login.ToString())),
                                    [ PeerVariable(NewPeer, "Url", $"ws://127.0.0.1:{@new.OCPPServerSettings.TCPPort}/elsewhere") ]
                                );

            Assert.That(rewrite.SetVariableResults.Single().AttributeStatusInfo?.ReasonCode, Is.EqualTo("ReadOnly"),
                        "The URL of an enabled peer was changed under its connection.");

            #endregion

            #region 5. The new CSMS reads the Device Model, and takes over

            var stationAtNew  = SourceRouting.To(NetworkingNode_Id.Parse(newLogin.ToString()));
            var reports       = new ConcurrentBag<(String At, Int64 RequestId)>();

            old. Node.OCPP.IN.OnNotifyReportRequestReceived += (timestamp, sender, connection, request, cancellationToken) => { reports.Add(("old", request.NotifyReportRequestId)); return Task.CompletedTask; };
            @new.Node.OCPP.IN.OnNotifyReportRequestReceived += (timestamp, sender, connection, request, cancellationToken) => { reports.Add(("new", request.NotifyReportRequestId)); return Task.CompletedTask; };

            var report = await @new.Node.GetBaseReport(stationAtNew, 4711, ReportBase.FullInventory);

            Assert.That(report.Status.ToString(), Is.EqualTo("Accepted"), $"The station would not report its Device Model to the new CSMS.{Story(station, @new)}");

            await Until(() => reports.Any(seen => seen is ("new", 4711)), "The Device Model reaching the new CSMS", station, @new);

            Assert.That(reports.Any(seen => seen is ("old", 4711)), Is.False, "The report the new CSMS asked for went to the old one as well.");

            // Which peer is in charge, as the station says it.
            var primary = await @new.Node.GetVariables(stationAtNew,
                                                       [ new GetVariableData(new Component("OCPPPeersController"), new Variable("Primary")) ]);

            Assert.That(primary.Results.FirstOrDefault()?.AttributeValue, Is.EqualTo(oldPeer), $"The station did not tell the new CSMS who is in charge.{Story(station, @new)}");

            var takeOver = await @new.Node.SetVariables(stationAtNew,
                                                        [ PeerVariable(oldPeer, "ConnectionMode", "OnDemand") ]);

            Assert.That(takeOver.SetVariableResults.Select(Said), Is.All.EqualTo("Accepted"), $"The new CSMS could not take over.{Story(station, @new)}");

            await Until(() => PrimaryOf(station) == NewPeer, "The new CSMS taking over", station, old, @new);

            Assert.That(station.Connections.Peers.First(peer => peer.Id == oldPeer).Role, Is.EqualTo(PeerRole.Service), "The old CSMS is not on demand now.");

            #endregion

            #region 6. The new CSMS asks for the connections, and closes the old one

            // The switchover closed nothing: both lines are the ones from before.
            await Task.Delay(TimeSpan.FromSeconds(1));

            Assert.Multiple(() => {
                Assert.That(DropsOf(old,  login),    Is.Zero,               $"The old connection dropped at the switchover.{Story(station, old)}");
                Assert.That(DropsOf(@new, newLogin), Is.EqualTo(newDrops),  $"The new connection dropped at the switchover.{Story(station, @new)}");
                Assert.That(ConnectedAtTheStation(station, oldPeer), Is.True, "The station has no connection to the old CSMS after the switchover.");
                Assert.That(ConnectedAtTheStation(station, NewPeer), Is.True, "The station has no connection to the new CSMS after the switchover.");
            });

            // The registration of the new line is the one in charge now.
            _ = station.SendBootNotifications();

            await Until(() => RegistrationAt(station, NewPeer) == "Accepted" && RegistrationOf(station) == "Accepted",
                        "The station registered with the new CSMS as the one in charge", station, @new);

            var connections  = await TheConnections(@new, newLogin);

            var oldOne  = connections.FirstOrDefault(connection => connection.Peer == oldPeer);
            var newOne  = connections.FirstOrDefault(connection => connection.Peer == NewPeer);

            Assert.Multiple(() => {
                Assert.That(oldOne,                  Is.Not.Null,                   $"The connection to the old CSMS was not listed.{Story(station, @new)}");
                Assert.That(newOne,                  Is.Not.Null,                   "The connection to the new CSMS was not listed.");
                Assert.That(newOne?.Self,            Is.True,                       "The connection the request came over is not marked as such.");
                Assert.That(newOne?.Role,            Is.EqualTo("Primary"));
                Assert.That(oldOne?.ConnectionMode,  Is.EqualTo("OnDemand"));
            });

            var closed = await CloseTheConnection(@new, newLogin, oldOne!.ConnectionId, "Migrated to the new CSMS.");

            Assert.That(closed, Is.True, $"The old connection was not closed.{Story(station, @new)}");

            await Until(() => !IsConnectedAt(old, login), "The old connection being closed", station, old, @new);

            // On demand, it is not made again by itself.
            await Task.Delay(TimeSpan.FromSeconds(3));

            Assert.Multiple(() => {
                Assert.That(IsConnectedAt(old,  login),    Is.False,              "The station connected to the old CSMS again.");
                Assert.That(IsConnectedAt(@new, newLogin), Is.True,               "The connection to the new CSMS is gone.");
                Assert.That(DropsOf(@new, newLogin),       Is.EqualTo(newDrops),  "The connection to the new CSMS dropped.");
                Assert.That(DropsOf(old,  login),          Is.EqualTo(1),         "The old connection dropped more than once - closed - or never.");
                Assert.That(PrimaryOf(station),            Is.EqualTo(NewPeer));
            });

            #endregion

        }

        #endregion


        #region (private) TestTheConnection(CSMS, Station, Peer)

        /// <summary>
        /// Have the station test the connection to the given peer, and wait for
        /// what it tells of it.
        /// </summary>
        private async Task<(Boolean OK, Int32 Steps, String?[] Stages, String? FailedAt, String Said)> TestTheConnection(Management  CSMS,
                                                                                                                         User_Id     Station,
                                                                                                                         String      Peer)
        {

            var told       = new TaskCompletionSource<protocols.OCPPv2_1.CS.NotifyConnectionTestResultRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestId  = Random.Shared.Next(1, Int32.MaxValue);

            OnNotifyConnectionTestResultRequestReceivedDelegate listener = (timestamp, sender, connection, request, cancellationToken) => {
                if (request.ConnectionTestRequestId == requestId)
                    told.TrySetResult(request);
                return Task.CompletedTask;
            };

            CSMS.Node.OCPP.IN.OnNotifyConnectionTestResultRequestReceived += listener;

            try
            {

                var response = await CSMS.Node.TestConnection(SourceRouting.To(NetworkingNode_Id.Parse(Station.ToString())), requestId, Peer);

                Assert.That(response.Status.ToString(), Is.EqualTo("Accepted"),
                            $"The station would not test the connection: {response.StatusInfo?.ReasonCode} {response.StatusInfo?.AdditionalInfo}{Story(chargingStation, CSMS)}");

                var done = await Task.WhenAny(told.Task, Task.Delay(Waiting));

                Assert.That(done, Is.SameAs(told.Task), $"The station did not tell the outcome of the test.{Story(chargingStation, CSMS)}");

                var test = told.Task.Result.Test;

                return (test.OK,
                        test.Steps.Count,
                        [.. test.Steps.Select(step => step.Stage)],
                        test.FailedAt,
                        String.Join(Environment.NewLine, test.Steps.Select(step => $"  {step.Elapsed:0.000} {step.Stage} {step.Level}: {step.Text}")));

            }
            finally
            {
                CSMS.Node.OCPP.IN.OnNotifyConnectionTestResultRequestReceived -= listener;
            }

        }

        #endregion

        #region (private) TheConnections(CSMS, Station) / CloseTheConnection(CSMS, Station, ConnectionId, Reason)

        /// <summary>
        /// The connections of the station, as it tells the given CSMS of them.
        /// </summary>
        private async Task<IReadOnlyList<protocols.OCPP.ConnectionInfo>> TheConnections(Management  CSMS,
                                                                                        User_Id     Station)
        {

            var response = await CSMS.Node.GetConnections(SourceRouting.To(NetworkingNode_Id.Parse(Station.ToString())));

            Assert.That(response.Result.ResultCode.ToString(), Is.EqualTo("OK"), $"The station did not list its connections: {response.Result.Description}{Story(chargingStation, CSMS)}");

            return [.. response.Connections];

        }

        /// <summary>
        /// Have the station close the given connection.
        /// </summary>
        private async Task<Boolean> CloseTheConnection(Management  CSMS,
                                                       User_Id     Station,
                                                       String      ConnectionId,
                                                       String      Reason)
        {

            var response = await CSMS.Node.CloseConnection(SourceRouting.To(NetworkingNode_Id.Parse(Station.ToString())), ConnectionId, Reason);

            return response.Status.ToString() == "Accepted";

        }

        #endregion

        #region (private) Helpers

        private const String webSocket  = "webSocket";
        private const String ssh        = "ssh";

        /// <summary>
        /// The fingerprint of the host key of the SSH server of the given CSMS,
        /// as a connection pins it: "SHA256:...".
        /// </summary>
        private static String HostKeyOf(Management CSMS)
            => CSMS.SSHHostKey!.Split(' ', 2)[1];

        private static SetVariableData PeerVariable(String  Peer,
                                                    String  Variable,
                                                    String  Value)

            => new (new Component("OCPPPeerController", Peer),
                    new Variable(Variable),
                    Value);

        private static String Said(SetVariableResult Result)

            => Result.AttributeStatus.ToString() +
               (Result.AttributeStatusInfo is StatusInfo info ? $" ({info.ReasonCode}: {info.AdditionalInfo})" : "");

        private static String? PrimaryOf(Station Station)

            => Station.Connections.Primaries.TryGetValue(ConnectionUse.OCPP, out var primary)
                   ? primary.Id
                   : null;

        /// <summary>
        /// How often the given login went away from the given CSMS, as its log
        /// says: over a WebSocket or over SSH.
        /// </summary>
        private static Int32 DropsOf(Management  CSMS,
                                     User_Id     Login)

            => CSMS.Log.Recent(1000).Count(entry => entry.Message.Contains($"'{Login}' went away"));

        private static Boolean ConnectedAtTheStation(Station  Station,
                                                     String   Peer)

            => Station.LiveConnections().Any(connection => connection.Peer.Id == Peer &&
                                                           connection.State?.Status == ConnectionStatus.Connected);

        private static String? RegistrationAt(Station  Station,
                                              String   Peer)

            => Station.LiveConnections().FirstOrDefault(connection => connection.Peer.Id == Peer) is LiveConnection live
                   ? Station.RegistrationStateOf(live.ConnectionId)
                   : null;

        #endregion

    }

}
