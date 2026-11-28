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
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using Station     = cloud.charging.open.ChargingStation.ChargingStation;
using Management  = cloud.charging.open.CSMS.CSMS;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests
{

    /// <summary>
    /// SSH to a charging station through its CSMS, end to end:
    /// <c>ssh -J admin@csms root@cs001</c>. The station reaches nothing but its
    /// CSMS's station port; asked with OpenSSHTunnel, it connects out with a tunnel -
    /// SSH over WebSocket, on that port, with its OCPP login - and the CSMS relays
    /// the operator's channel to it. SSH runs end to end between the operator and the
    /// station: the station's host key is the one checked, and its account the one
    /// signed in to.
    /// </summary>
    /// <remarks>
    /// One station and one CSMS per test, on fresh ports from the node's test kit,
    /// with their time servers switched off: nothing here leaves the machine.
    /// </remarks>
    [TestFixture]
    public class SSHTunnelTests
    {

        #region Data

        private static readonly User_Id   Root          = Station.DefaultAdminUser;
        private static readonly User_Id   Admin         = User_Id.Parse("admin01");
        private static readonly User_Id   CPO           = User_Id.Parse("cpo01");
        private static readonly User_Id   StationLogin  = User_Id.Parse("cs001");

        private static readonly TimeSpan  Patience      = TimeSpan.FromSeconds(30);

        private readonly ISshHostKey               rootKey      = SshHostKey.GenerateEd25519();
        private readonly ISshHostKey               adminKey     = SshHostKey.GenerateEd25519();
        private readonly ISshHostKey               cpoKey       = SshHostKey.GenerateEd25519();

        private readonly List<Station>             stations     = [];
        private readonly List<String>              directories  = [];
        private readonly ConcurrentBag<DNSClient>  resolvers    = [];
        private readonly ConcurrentQueue<String>   atTheCSMS    = new ();
        private readonly ConcurrentQueue<String>   fromTheCSMS  = new ();

        private Station?     station;
        private Management?  csms;

        #endregion

        #region TearDown

        [TearDown]
        public async Task TakeThemAwayAgain()
        {

            foreach (var station in stations)
                await station.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            foreach (var resolver in resolvers)
                resolver.Dispose();

            foreach (var directory in directories)
                TestParties.Remove(directory);

            stations.   Clear();
            directories.Clear();
            resolvers.  Clear();
            atTheCSMS.  Clear();
            fromTheCSMS.Clear();

            station  = null;
            csms     = null;

        }

        #endregion


        #region (private) The CSMS and the station

        /// <summary>
        /// A name resolver with its servers written down: nothing here resolves a
        /// name, everything is connected to at 127.0.0.1.
        /// </summary>
        private DNSClient Resolver()
        {

            var resolver = new DNSClient(SearchForIPv4DNSServers:  false,
                                         SearchForIPv6DNSServers:  false,
                                         ManualDNSServers:         [
                                             new DNSServerConfig(IPv6Address.Parse("2001:db8::53"), IPPort.DNS)
                                         ]);

            resolvers.Add(resolver);

            return resolver;

        }

        /// <summary>
        /// A CSMS that takes stations over a WebSocket, with its SSH server on and an
        /// administrator and a CPO who sign in to it with their keys.
        /// </summary>
        private async Task<Management> ACSMS()
        {

            var directory = TestParties.TemporaryDirectory("csms-ssh-tunnels");
            directories.Add(directory);

            csms = await TestPorts.StartedOnFreshPorts(() => {

                       Directory.CreateDirectory(directory);

                       var configFile = Path.Combine(directory, "configuration.json");

                       File.WriteAllText(configFile, new JObject(
                           new JProperty("nts",              TestParties.NoTimeServers),
                           new JProperty("webSocketServer",  new JObject(
                               new JProperty("enabled",               true),
                               new JProperty("address",               "127.0.0.1"),
                               new JProperty("port",                  TestPorts.Free().ToUInt16()),
                               new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                               new JProperty("subprotocols",          new JArray("ocpp2.1", "ocpp2.0.1"))
                           )),
                           new JProperty("ssh",              new JObject(
                               new JProperty("enabled",               true),
                               new JProperty("port",                  TestPorts.Free().ToUInt16())
                           ))
                       ).ToString());

                       return new Management(
                                  DNSClient:       Resolver(),
                                  HTTPPort:        TestPorts.Free(),
                                  AccountsPath:    Path.Combine(directory, "accounts"),
                                  ConfigFile:      new WWCPConfigFile(configFile),
                                  LogToConsole:    false,
                                  BridgeDebugLog:  false
                              );

                   });

            csms.Node.OCPP.IN. OnJSONRequestMessageReceived += (timestamp, sender, connection, request, cancellationToken) => {
                atTheCSMS.Enqueue(request.Action);
                return Task.CompletedTask;
            };

            csms.Node.OCPP.OUT.OnJSONRequestMessageSent     += (timestamp, sender, connection, request, result, cancellationToken) => {
                fromTheCSMS.Enqueue(request.Action);
                return Task.CompletedTask;
            };

            await MakeAccount(csms, Admin, WWCPNode.AdminRole.ToString(), adminKey);
            await MakeAccount(csms, CPO,   "cpo",                         cpoKey);

            return csms;

        }

        private Management CSMS
            => csms ?? throw new InvalidOperationException("No CSMS is running.");

        /// <summary>
        /// A station that reports to the CSMS over a WebSocket, with its SSH server on
        /// or off and a key for root: started, booted and accepted.
        /// </summary>
        private async Task<Station> AStation(Boolean SSH = true)
        {

            var directory = TestParties.TemporaryDirectory("cs-ssh-tunnels");
            directories.Add(directory);

            Directory.CreateDirectory(directory);

            var configFile = Path.Combine(directory, "configuration.json");

            File.WriteAllText(configFile, new JObject(
                new JProperty("nts",  TestParties.NoTimeServers),
                new JProperty("ssh",  new JObject(
                    new JProperty("enabled",  SSH),
                    new JProperty("port",     TestPorts.Free().ToUInt16())
                ))
            ).ToString());

            const String password = "a-password-long-enough-for-ocpp";

            Assert.That(CSMS.WebSocketLogins.TrySetPasswordAuthentication(StationLogin, password, null, I18NString.Create("tests"), out var error), Is.True, error);

            var attempt = 0;

            station = await TestPorts.StartedOnFreshPorts(() => {

                          if (attempt++ > 0)
                          {
                              var json = JObject.Parse(File.ReadAllText(configFile));
                              json["ssh"]!["port"] = TestPorts.Free().ToUInt16();
                              File.WriteAllText(configFile, json.ToString());
                          }

                          var made = new Station(
                                         DNSClient:       Resolver(),
                                         HTTPPort:        TestPorts.Free(),
                                         NoKiosk:         true,
                                         AccountsPath:    Path.Combine(directory, "accounts"),
                                         ConfigFile:      new WWCPConfigFile(configFile),
                                         LogToConsole:    false,
                                         BridgeDebugLog:  false
                                     );

                          stations.Add(made);

                          Assert.That(made.Connections.TryAddPasswordAuthentication(StationLogin, password, I18NString.Create("The CSMS"), out var authentication, out var problem),
                                      Is.True, problem);

                          Assert.That(made.Connections.TryAddConnection(I18NString.Create("The CSMS over a WebSocket"),
                                                                        URL.Parse($"ws://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value.ToUInt16()}"),
                                                                        "csms",
                                                                        true,
                                                                        authentication,
                                                                        null,
                                                                        out _,
                                                                        out problem),
                                      Is.True, problem);

                          return made;

                      });

            if (SSH)
            {
                var added = await station.AuthorizeSSHKey(Root, LineOf(rootKey));
                Assert.That(added.IsAdded, Is.True, added.Reason);
            }

            // Sent by no node by itself: asked for, as after a reboot.
            _ = station.SendBootNotifications();

            await Until(() => atTheCSMS.Contains("BootNotification"),                                       "The station's BootNotification reaching the CSMS");
            await Until(() => station.RegistrationJSON()["2.1"]?["state"]?.Value<String>() == "Accepted",   "The station being accepted by the CSMS");

            return station;

        }

        private Station TheStation
            => station ?? throw new InvalidOperationException("No station is running.");

        /// <summary>
        /// An account of the given node, in the given role, with the given key.
        /// </summary>
        private static async Task MakeAccount(WWCPNode Node, User_Id Account, String Role, ISshHostKey Key)
        {

            await Node.ExtAPI.AddUser(new User(Account, I18NString.Create(Languages.en, Account.ToString()), SimpleEMailAddress.Parse($"{Account}@localhost")),
                                      SkipDefaultNotifications: true, SkipNewUserEMail: true, SkipNewUserNotifications: true);

            Node.ExtAPI.TryGetUser(Account, out var stored);
            Node.ExtAPI.TryGetUserGroup(UserGroup_Id.Parse(Role), out var group);

            Assert.That((await Node.ExtAPI.AddUserToUserGroup((User) stored!, User2UserGroupEdgeLabel.IsMember, (UserGroup) group!)).IsSuccess,
                        Is.True, $"'{Account}' joining {Role}");

            var added = await Node.AuthorizeSSHKey(Account, LineOf(Key));

            Assert.That(added.IsAdded, Is.True, added.Reason);

        }

        private static String LineOf(ISshHostKey Key)
            => SshPublicKey.FromHostKey(Key).ToAuthorizedKeyLine();

        #endregion

        #region (private) ssh -J

        /// <summary>
        /// <c>ssh -J account@csms root@station</c>: root of the station, with the
        /// station's host key, through the CSMS as the given account with its key.
        /// </summary>
        private Task<SSHClient> ThroughTheCSMS(User_Id      Account,
                                               ISshHostKey  AccountKey,
                                               String?      StationName  = null)

            => SSHClient.Connect(
                   StationName ?? StationLogin.ToString(),
                   IPPort.SSH,
                   new SSHClientOptions {
                       Username         = User_Id.Parse(Root.ToString()),
                       VerifyHostKey    = blob => TheStation.SSHHostKey == $"ssh-ed25519 {SshFingerprint.Sha256(blob)}",
                       Credentials      = [ rootKey ],
                       ProxyJump        = [ new SSHJumpHost("127.0.0.1", CSMS.SSHPort!.Value, User_Id.Parse(Account.ToString())) ],
                       JumpHostOptions  = _ => new SSHClientOptions {
                                                   Username       = User_Id.Parse(Account.ToString()),
                                                   VerifyHostKey  = blob => CSMS.SSHHostKey == $"ssh-ed25519 {SshFingerprint.Sha256(blob)}",
                                                   Credentials    = [ AccountKey ]
                                               }
                   }
               ).AsTask().WaitAsync(Patience);

        #endregion

        #region (private) Until(Condition, What) / Story()

        /// <summary>
        /// Wait for something to become true, or fail saying what did not happen,
        /// and what the station and the CSMS said meanwhile.
        /// </summary>
        private async Task Until(Func<Boolean> Condition, String What)
        {

            var until = DateTimeOffset.UtcNow + Patience;

            while (!Condition())
            {

                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within {Patience.TotalSeconds:F0} s.{Story()}");

                await Task.Delay(25);

            }

        }

        /// <summary>
        /// What the CSMS and the station said, for a test that failed.
        /// </summary>
        private String Story()

            => String.Join(
                   Environment.NewLine,
                   new[] { "", "What was said:" }.
                       Concat(csms?.   Log.Recent(100).Select(entry => $"  CSMS {entry.Timestamp:HH:mm:ss.fff} [{entry.LevelName}] {entry.Message}") ?? []).
                       Concat(station?.Log.Recent(100).Select(entry => $"  CS   {entry.Timestamp:HH:mm:ss.fff} [{entry.LevelName}] {entry.Message}") ?? [])
               );

        #endregion


        #region AnAdministrator_ReachesTheStation_ThroughTheCSMS()

        /// <summary>
        /// The administrator of the CSMS asks it, as a jump host, for the station: the
        /// CSMS sends OpenSSHTunnel, the station connects out with the tunnel, and SSH
        /// runs end to end - the station's host key checked, root of the station
        /// signed in. Once the operator lets go, the tunnel is gone.
        /// </summary>
        [Test]
        public async Task AnAdministrator_ReachesTheStation_ThroughTheCSMS()
        {

            await ACSMS();
            await AStation();

            await using (var client = await ThroughTheCSMS(Admin, adminKey))
            {

                Assert.Multiple(() => {
                    Assert.That($"ssh-ed25519 {SshFingerprint.Sha256(client.ServerHostKey)}", Is.EqualTo(TheStation.SSHHostKey), $"Not the station's host key.{Story()}");
                    Assert.That(fromTheCSMS.Count(action => action == "OpenSSHTunnel"),          Is.EqualTo(1),                  $"The CSMS did not ask the station once.{Story()}");
                    Assert.That(CSMS.OpenSSHTunnels,                                              Is.EqualTo(1));
                });

            }

            await Until(() => CSMS.OpenSSHTunnels == 0, "The tunnel ending once the operator let go");

        }

        #endregion

        #region ACPO_MayNotOpenATunnel()

        /// <summary>
        /// A CPO signs in to the CSMS, and may not open a tunnel: that takes
        /// "ssh-tunnels:run", which only the administrators hold. The station is never
        /// asked.
        /// </summary>
        [Test]
        public async Task ACPO_MayNotOpenATunnel()
        {

            await ACSMS();
            await AStation();

            Assert.CatchAsync(async () => await (await ThroughTheCSMS(CPO, cpoKey)).DisposeAsync());

            Assert.That(fromTheCSMS.Count(action => action == "OpenSSHTunnel"), Is.Zero, $"The station was asked for a tunnel nobody may open.{Story()}");

        }

        #endregion

        #region AStationTheCSMSDoesNotServe_IsNoDestination()

        /// <summary>
        /// A name the CSMS knows no station by is no destination: refused, as this
        /// CSMS forwards no ports, and nobody is asked.
        /// </summary>
        [Test]
        public async Task AStationTheCSMSDoesNotServe_IsNoDestination()
        {

            await ACSMS();
            await AStation();

            Assert.CatchAsync(async () => await (await ThroughTheCSMS(Admin, adminKey, "cs999")).DisposeAsync());

            Assert.That(fromTheCSMS.Count(action => action == "OpenSSHTunnel"), Is.Zero);

        }

        #endregion

        #region TheStationsName_InAnyCase_IsTheStation()

        /// <summary>
        /// OpenSSH lowercases the host of a jump: "ssh -J ... root@CP001" asks the CSMS
        /// for "cp001". A station is found by its name in any case, and named as it
        /// signed in - here "cs001", asked for as "CS001" - in what the CSMS says, for
        /// a tunnel opened and for one refused.
        /// </summary>
        [Test]
        public async Task TheStationsName_InAnyCase_IsTheStation()
        {

            await ACSMS();
            await AStation();

            var askedFor = StationLogin.ToString().ToUpperInvariant();

            await using (var client = await ThroughTheCSMS(Admin, adminKey, askedFor))
            {
                Assert.That($"ssh-ed25519 {SshFingerprint.Sha256(client.ServerHostKey)}", Is.EqualTo(TheStation.SSHHostKey), $"Not the station's host key.{Story()}");
            }

            Assert.CatchAsync(async () => await (await ThroughTheCSMS(CPO, cpoKey, askedFor)).DisposeAsync());

            await Until(() => CSMS.Log.Recent(100).Any(entry => entry.Message.Contains($"reached '{StationLogin}' over SSH")),
                        $"The CSMS naming the station it reached '{StationLogin}', as it signed in");

            await Until(() => CSMS.Log.Recent(100).Any(entry => entry.Message.Contains($"for a tunnel to '{StationLogin}', and was refused")),
                        $"The CSMS naming the station it refused a tunnel to '{StationLogin}', as it signed in");

            Assert.That(CSMS.Log.Recent(100).Any(entry => entry.Message.Contains($"'{askedFor}'")), Is.False, $"The CSMS named the station as it was asked for.{Story()}");

        }

        #endregion

        #region AStationWithoutSSH_SaysSo()

        /// <summary>
        /// A station whose SSH server is off refuses the tunnel: the CSMS asked, the
        /// station said no, and the operator's hop ends.
        /// </summary>
        [Test]
        public async Task AStationWithoutSSH_SaysSo()
        {

            await ACSMS();
            await AStation(SSH: false);

            Assert.CatchAsync(async () => await (await ThroughTheCSMS(Admin, adminKey)).DisposeAsync());

            await Until(() => CSMS.Log.Recent(100).Any(entry => entry.Message.Contains("the station refused it") && entry.Message.Contains("SSHIsOff")),
                        "The CSMS saying that the station refused the tunnel, its SSH being off");

        }

        #endregion

    }

}
