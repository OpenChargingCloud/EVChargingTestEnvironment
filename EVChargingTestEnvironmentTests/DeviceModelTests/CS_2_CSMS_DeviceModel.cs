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

using System.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.OCPPv2_1;
using cloud.charging.open.protocols.OCPPv2_1.CSMS;

using cloud.charging.open.TestEnvironment.Tests.Connections.HopByHop;

using Management      = cloud.charging.open.CSMS.CSMS;
using Station         = cloud.charging.open.ChargingStation.ChargingStation;
using NameServer      = cloud.charging.open.DNSServer.DNSServerNode;
using NameServerTLS   = org.GraphDefined.Vanaheimr.Hermod.DNS.DNSServer;
using DNSClientEntry  = cloud.charging.open.DNSServer.DNSClientEntry;
using DeviceModelKey  = (string Component, string? Instance, string Variable, string? VariableInstance);

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.DeviceModel
{

    /// <summary>
    /// A charging station connects to a CSMS via OCPP 2.1 as JSON over a
    /// WebSocket. The first thing the CSMS does is to read the complete
    /// Device Model of the station (GetBaseReport FullInventory); then it
    /// checks one part of it in detail against what the station was told:
    /// its name resolution (Secure DNS) in one test, its time servers
    /// (Secure Time Synchronization) in another. In a third, the CSMS
    /// changes the name resolution itself and has the station resolve
    /// through a name server of the test's own.
    /// </summary>
    /// <remarks>
    /// The tests DNS and NTS run twice: once with the station configured in
    /// C#, after its start and through the same calls its web interface uses,
    /// and once with the very same settings read from its configuration file
    /// at construction. The expected values are written down here as
    /// literals, as an operator would read them in OCPP, and not taken from
    /// the station's own JSON - which is what the Device Model is made from.
    /// None of their name servers or time servers is ever asked: the
    /// addresses are documentation addresses, and every group of time
    /// servers is switched off. Only the name server DNS_ChangedByTheCSMS
    /// starts is asked, on the loopback address.
    /// </remarks>
    [TestFixture]
    public partial class CS_2_CSMS_DeviceModel : AHopByHopTest
    {

        #region Data

        /// <summary>
        /// The station configured by C# calls after its start.
        /// </summary>
        public const String ByCode    = "code";

        /// <summary>
        /// The station configured by its configuration file.
        /// </summary>
        public const String FromFile  = "file";

        /// <summary>
        /// The name the name server of a test answers for, and the address it answers with.
        /// </summary>
        private const String  TestName      = "station-test.example.org";
        private const String  TestAddress   = "192.0.2.77";

        /// <summary>
        /// A name the name server is given only after the station was pointed at it.
        /// </summary>
        private const String  LaterName     = "later.example.org";
        private const String  LaterAddress  = "192.0.2.88";

        /// <summary>
        /// The id the CSMS gives the name server it adds.
        /// </summary>
        private const String  Ours          = "ours";

        /// <summary>
        /// The login the station signs in with at the name server over SSH.
        /// </summary>
        private static readonly User_Id  SSHLogin  = User_Id.Parse("cs-dns");

        /// <summary>
        /// The group of NameServerRootCertificate roots the CSMS installs the test's CA in.
        /// </summary>
        private const String  RootGroup     = "testca";


        private DNSClient?        dnsClient;
        private DNSClient?        stationDNSClient;
        private Station?          chargingStation;
        private Management?       csms;
        private SourceRouting?    stationAtTheCSMS;

        private NameServer?       nameServer;
        private NameServerTLS?    nameServerTLS;
        private InMemoryDNSZone?  zoneOverTLS;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task Start()
        {

            dnsClient          = new DNSClient(
                                     SearchForIPv6DNSServers: false
                                 );

            var csmsDirectory  = NewServedNodeDirectory("csms");

            csms               = new Management(
                                     DNSClient:        dnsClient,
                                     HTTPPort:         TestPorts.Free(),
                                     AccountsPath:     csmsDirectory.Accounts,
                                     ConfigFile:       csmsDirectory.ConfigFile,
                                     LogToConsole:     false,
                                     BridgeDebugLog:   false
                                 );

            await csms.Start();

        }


        [TearDown]
        public async Task Stop()
        {

            if (chargingStation is not null)
            {
                await chargingStation.Stop();
                await chargingStation.DisposeAsync();
            }

            if (csms is not null)
            {
                await csms.Stop();
                await csms.DisposeAsync();
            }

            if (nameServer is not null)
            {
                await nameServer.Stop();
                await nameServer.DisposeAsync();
            }

            if (nameServerTLS is not null)
                await nameServerTLS.Stop();

            if (meter is not null)
            {
                await meter.Stop();
                await meter.DisposeAsync();
            }

            RemoveTheMetersAuthorities();

            await StopTheTimeServer();

            chargingStation   = null;
            csms              = null;
            nameServer        = null;
            nameServerTLS     = null;
            zoneOverTLS       = null;
            stationAtTheCSMS  = null;
            meter             = null;
            meterPKI          = null;

        }

        #endregion


        #region DNS(Source)

        /// <summary>
        /// The CSMS reads the complete Device Model of the station, and finds
        /// in DNSClientController and DNSServerController the name resolution
        /// the station was given: name servers over TLS, pinned and trusted on
        /// first use, and one over SSH - and none in clear text.
        /// </summary>
        /// <param name="Source">How the station was given it: by C#, or by its configuration file.</param>
        [TestCase(ByCode)]
        [TestCase(FromFile)]
        public async Task DNS(String Source)
        {

            #region The station: told by C#, or by its file

            var station = await StartTheStation(
                                    "cs-dns",
                                    Source == FromFile
                                        ? [ new JProperty("nts", TestParties.NoTimeServers),
                                            new JProperty("dns", DNSSectionOfTheFile) ]
                                        : [ new JProperty("nts", TestParties.NoTimeServers) ]
                                );

            if (Source == ByCode)
                Assert.That(station.TryUpdateDNSConfiguration(DNSConfigurationInCode.ToJSON(), out var error),
                            Is.True,
                            $"The station did not take its name resolution: {error}");

            #endregion

            await Connect(station);

            var deviceModel = await ReadTheDeviceModel(station);

            #region The client: DNSClientController

            Assert.Multiple(() => {

                Expect(deviceModel, "DNSClientController", null, "Enabled",           "true");
                Expect(deviceModel, "DNSClientController", null, "QueryTimeout",      "3.5");
                Expect(deviceModel, "DNSClientController", null, "MaxRetries",        "4");
                Expect(deviceModel, "DNSClientController", null, "RecursionDesired",  "Unset");
                Expect(deviceModel, "DNSClientController", null, "UseCache",          "false");
                Expect(deviceModel, "DNSClientController", null, "DNSSECOK",          "true");
                Expect(deviceModel, "DNSClientController", null, "FollowCNAMEs",      "true");
                Expect(deviceModel, "DNSClientController", null, "MaxCNAMEFollows",   "7");
                Expect(deviceModel, "DNSClientController", null, "EncryptedOnly",     "true");
                Expect(deviceModel, "DNSClientController", null, "ServerSource",      "Manual");
                Expect(deviceModel, "DNSClientController", null, "Servers",           "ns-tls,ns-tofu,ns-ssh");

            });

            #endregion

            #region DNS over TLS, pinned: DNSServerController[ns-tls]

            Assert.Multiple(() => {

                Expect(deviceModel, "DNSServerController", "ns-tls", "Address",          "203.0.113.53");
                Expect(deviceModel, "DNSServerController", "ns-tls", "Port",             "853");
                Expect(deviceModel, "DNSServerController", "ns-tls", "Transport",        "TLS");
                Expect(deviceModel, "DNSServerController", "ns-tls", "QueryTimeout",     "2");
                Expect(deviceModel, "DNSServerController", "ns-tls", "CertificatePins",  $"{CertificatePinA},{CertificatePinB}");
                Expect(deviceModel, "DNSServerController", "ns-tls", "RootPins",         RootPin);
                Expect(deviceModel, "DNSServerController", "ns-tls", "OnPinMismatch",    "Record");
                Expect(deviceModel, "DNSServerController", "ns-tls", "TrustOnFirstUse",  "None");
                Expect(deviceModel, "DNSServerController", "ns-tls", "RootCAs",          "");

                // Never asked: nothing was seen of it.
                Expect(deviceModel, "DNSServerController", "ns-tls", "CertificateStatus",       "");
                Expect(deviceModel, "DNSServerController", "ns-tls", "CertificateFingerprint",  "");

                // Nothing of SSH on a server over TLS.
                Expect(deviceModel, "DNSServerController", "ns-tls", "SSHHostKeyPins",   "");

            });

            #endregion

            #region DNS over TLS, trusted on first use, anchored at a group of roots: DNSServerController[ns-tofu]

            Assert.Multiple(() => {

                Expect(deviceModel, "DNSServerController", "ns-tofu", "Address",          "192.0.2.153");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "Port",             "8853");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "Transport",        "TLS");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "QueryTimeout",     "");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "CertificatePins",  "");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "RootPins",         "");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "OnPinMismatch",    "Refuse");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "TrustOnFirstUse",  "Root");
                Expect(deviceModel, "DNSServerController", "ns-tofu", "RootCAs",          RootGroup);

            });

            #endregion

            #region DNS over SSH: DNSServerController[ns-ssh]

            Assert.Multiple(() => {

                Expect(deviceModel, "DNSServerController", "ns-ssh", "Address",          "198.51.100.53");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "Port",             "2222");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "Transport",        "SSH");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "SSHUserName",      "dns-cs");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "SSHHostKeyPins",   HostKeyPin);
                Expect(deviceModel, "DNSServerController", "ns-ssh", "SSHHostCAs",       HostCAPin);
                Expect(deviceModel, "DNSServerController", "ns-ssh", "SSHConnection",    "Dedicated");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "OnPinMismatch",    "Record");

                // Never asked: no answer of the server yet.
                Expect(deviceModel, "DNSServerController", "ns-ssh", "SSHStatus",              "");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "SSHHostKeyFingerprint",  "");

                // The key the station signs in with there: one to give its operator.
                Assert.That(Value(deviceModel, "DNSServerController", "ns-ssh", "SSHClientPublicKey"), Does.StartWith("ssh-"),
                            "DNSServerController[ns-ssh].SSHClientPublicKey");

                // No certificate pins on a server over SSH.
                Expect(deviceModel, "DNSServerController", "ns-ssh", "CertificatePins",  "");
                Expect(deviceModel, "DNSServerController", "ns-ssh", "RootPins",         "");

            });

            #endregion

            #region No name server beyond the three

            Assert.That(deviceModel.Keys.Where(key => key.Component == "DNSServerController").
                                         Select(key => key.Instance).
                                         Distinct(),
                        Is.EquivalentTo(new[] { "ns-tls", "ns-tofu", "ns-ssh" }),
                        "The Device Model shows other name servers than the station was given.");

            #endregion

            #region ...and what the station's DNS client itself does

            // The Device Model says what the client does, not only what was
            // written down: the client the station was handed is the one
            // that was reconfigured.
            var client = stationDNSClient!;

            Assert.Multiple(() => {

                Assert.That(client.QueryTimeout,     Is.EqualTo(TimeSpan.FromSeconds(3.5)));
                Assert.That(client.MaxRetries,       Is.EqualTo(4));
                Assert.That(client.UseCache,         Is.False);
                Assert.That(client.DnssecOK,         Is.True);
                Assert.That(client.FollowCNAMEs,     Is.True);
                Assert.That(client.MaxCNAMEFollows,  Is.EqualTo(7));

                Assert.That(client.DNSServers.Select(server => $"{server.Transport} {server.IPAddress} {server.Port}"),
                            Is.EquivalentTo(new[] { "TLS 203.0.113.53 853",
                                                    "TLS 192.0.2.153 8853",
                                                    "SSH 198.51.100.53 2222" }));

            });

            #endregion

        }

        #endregion

        #region DNS_ChangedByTheCSMS(Transport)

        /// <summary>
        /// The CSMS reads the complete Device Model of the station - which
        /// resolves names as its operating system does - and then points it at
        /// a name server of the test's own, by SetVariables of
        /// DNSClientController and DNSServerController, over TCP, TLS or SSH.
        /// It reads the Device Model again and finds that server in it, and has
        /// the station resolve through it with QueryDNS: the answers are those
        /// of the test's server, a name it is given only afterwards included.
        /// </summary>
        /// <remarks>
        /// Over TCP and over SSH the name server is a DNSServerNode, a WWCP
        /// node like the station; the station signs in at it over SSH with the
        /// key the CSMS read from its Device Model, and the CSMS pins the host
        /// key the server shows. Over TLS - which the DNSServerNode does not
        /// serve - it is the DNS server of Hermod with a certificate of the
        /// test's CA, which the CSMS installs on the station as a
        /// NameServerRootCertificate of a group of its own, and pins.
        /// </remarks>
        /// <param name="Transport">How the station asks the name server: "TCP", "TLS" or "SSH".</param>
        [TestCase("TCP")]
        [TestCase("TLS")]
        [TestCase("SSH")]
        public async Task DNS_ChangedByTheCSMS(String Transport)
        {

            var station      = await StartTheStation("cs-dns-change", [ new JProperty("nts", TestParties.NoTimeServers) ]);
            var csms         = this.csms!;

            await Connect(station);

            #region 1. The CSMS reads the complete Device Model: the station resolves as its operating system does

            var before       = await ReadTheDeviceModel(station);

            Assert.Multiple(() => {
                Expect(before, "DNSClientController", null, "ServerSource", "System");
                Assert.That(Value(before, "DNSClientController", null, "Servers").Split(',', StringSplitOptions.RemoveEmptyEntries), Does.Not.Contain(Ours));
            });

            #endregion

            #region 2. The name server of the test, and what the CSMS needs to believe it

            IPPort  port;
            String  pin;
            var     variables  = new List<SetVariableData>();

            switch (Transport)
            {

                case "TCP":
                    nameServer = await StartTheNameServer();
                    port       = nameServer.TCPSocket!.Value.Port;
                    pin        = "";
                    break;


                case "SSH":

                    nameServer = await StartTheNameServer();
                    port       = nameServer.SSHPort!.Value;
                    pin        = nameServer.SSHHostKey!.Split(' ', 2)[1];

                    // The key the station signs in with at its name servers,
                    // as the Device Model just read says it: the one the
                    // operator of the name server is given.
                    var stationsKey = Value(before, "SSHClientController", null, "ClientPublicKey", "DNS");

                    Assert.That(stationsKey, Does.StartWith("ssh-"), "The Device Model has no key the station signs in with at its name servers.");

                    Assert.That(nameServer.TrySetSSHClients([ new DNSClientEntry(SSHLogin.ToString(), [ stationsKey ]) ], out var refused),
                                Is.True,
                                refused);

                    variables.Add(ServerVariable("SSHUserName",     SSHLogin.ToString()));
                    variables.Add(ServerVariable("SSHHostKeyPins",  pin));

                    break;


                case "TLS":

                    var (fullChain, _, certificate) = AServerCertificateOfTheTestCAAsPEM("127.0.0.1");

                    zoneOverTLS    = new InMemoryDNSZone().
                                         Add(new A(DomainName.Parse(TestName + "."), DNSQueryClasses.IN, TimeSpan.FromMinutes(1), IPv4Address.Parse(TestAddress)));

                    nameServerTLS  = new NameServerTLS(
                                         new AuthoritativeDNSRequestHandler(zoneOverTLS),
                                         new DNSServerOptions {
                                             EnableUDPUnicast      = false,
                                             EnableUDPMulticast    = false,
                                             EnableTCPUnicast      = false,
                                             EnableTLSUnicast      = true,
                                             TLSUnicastSocket      = new IPSocket(IPv4Address.Localhost, IPPort.Parse(0)),
                                             TLSServerCertificate  = certificate
                                         }
                                     );

                    await nameServerTLS.Start();

                    port           = nameServerTLS.ActiveTLSUnicastSocket!.Value.Port;
                    pin            = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();

                    // The root of the test's CA, for name servers of the
                    // group RootGroup alone.
                    var installed  = await csms.Node.InstallCertificate(
                                               stationAtTheCSMS!,
                                               InstallCertificateUse.NameServerRootCertificate,
                                               protocols.OCPP.Certificate.Parse(TheCAIn(fullChain)),
                                               CertificateGroup.Parse(RootGroup)
                                           );

                    Assert.That(installed.Status, Is.EqualTo(InstallCertificateStatus.Accepted),
                                $"The station did not take the root of the test's CA for its name servers: {installed.StatusInfo?.ReasonCode} {installed.StatusInfo?.AdditionalInfo}{Story(station, csms)}");

                    variables.Add(ServerVariable("CertificatePins",  pin));
                    variables.Add(ServerVariable("RootCAs",          RootGroup));

                    break;


                default:
                    throw new ArgumentException($"'{Transport}' is no transport these tests know.", nameof(Transport));

            }

            #endregion

            #region 3. The CSMS points the station at it, all or nothing

            variables.InsertRange(0, [

                // The test's name server alone, and every answer asked anew.
                new SetVariableData(new Component("DNSClientController"), new Variable("Servers"),   Ours),
                new SetVariableData(new Component("DNSClientController"), new Variable("UseCache"),  "false"),

                ServerVariable("Address",    "127.0.0.1"),
                ServerVariable("Port",       port.ToString()),
                ServerVariable("Transport",  Transport)

            ]);

            var changed = await csms.Node.SetVariables(
                                    stationAtTheCSMS!,
                                    variables,
                                    // A new name server comes with its Address in the same request.
                                    DataConsistencyModel: DataConsistencyModel.ACID
                                );

            Assert.That(changed.SetVariableResults.Select(result => $"{result.Component.Name}[{result.Component.Instance}].{result.Variable.Name}: {result.AttributeStatus} {result.AttributeStatusInfo?.ReasonCode} {result.AttributeStatusInfo?.AdditionalInfo}".TrimEnd()),
                        Has.All.Contains(": Accepted"),
                        $"The station was not pointed at the test's name server.{Story(station, csms)}");

            #endregion

            #region 4. The CSMS reads the complete Device Model again, and finds it there

            var after = await ReadTheDeviceModel(station);

            Assert.Multiple(() => {

                Expect(after, "DNSClientController", null, "Servers",       Ours);
                Expect(after, "DNSClientController", null, "ServerSource",  "Manual");
                Expect(after, "DNSClientController", null, "UseCache",      "false");

                Expect(after, "DNSServerController", Ours, "Address",       "127.0.0.1");
                Expect(after, "DNSServerController", Ours, "Port",          port.ToString());
                Expect(after, "DNSServerController", Ours, "Transport",     Transport);

                switch (Transport)
                {

                    case "SSH":
                        Expect(after, "DNSServerController", Ours, "SSHUserName",      SSHLogin.ToString());
                        Expect(after, "DNSServerController", Ours, "SSHHostKeyPins",   pin);
                        Expect(after, "DNSServerController", Ours, "CertificatePins",  "");
                        break;

                    case "TLS":
                        Expect(after, "DNSServerController", Ours, "CertificatePins",  pin);
                        Expect(after, "DNSServerController", Ours, "RootCAs",          RootGroup);
                        Expect(after, "DNSServerController", Ours, "SSHHostKeyPins",   "");
                        break;

                }

                Assert.That(after.Keys.Where(key => key.Component == "DNSServerController").Select(key => key.Instance).Distinct(),
                            Is.EquivalentTo(new[] { Ours }),
                            "The station kept other name servers beside the test's.");

            });

            #endregion

            #region 5. The station resolves through it, as the CSMS asks it to

            var asked     = nameServer?.RequestsReceived ?? 0;

            var resolved  = await csms.Node.QueryDNS(
                                      stationAtTheCSMS!,
                                      TestName,
                                      [ "A" ],
                                      ServerId:        Ours,
                                      RequestTimeout:  Waiting
                                  );

            Assert.That(resolved.Status, Is.EqualTo(GenericStatus.Accepted),
                        $"The station did not resolve '{TestName}': {resolved.StatusInfo?.ReasonCode} {resolved.StatusInfo?.AdditionalInfo} {resolved.Error}{Story(station, csms, nameServer)}");

            Assert.Multiple(() => {

                Assert.That(resolved.Answers.Select(answer => answer.Value), Is.EquivalentTo(new[] { TestAddress }),
                            $"'{TestName}' was not answered as the test's name server answers it.");

                Assert.That(resolved.TimedOut, Is.Not.True, "The query timed out.");

                if (nameServer is not null)
                    Assert.That(nameServer.RequestsReceived, Is.GreaterThan(asked), "The test's name server was not asked.");

            });

            #endregion

            #region 6. A name the test's server is given only now: answered at once, nothing cached

            if (nameServer is not null)
            {
                var added = nameServer.Add(DNSResourceRecordTypes.A, LaterName + ".", LaterAddress, "60", "test");
                Assert.That(added.Outcome, Is.EqualTo(cloud.charging.open.DNSServer.RecordsChangeOutcome.Changed), added.Said);
            }
            else
                zoneOverTLS!.Add(new A(DomainName.Parse(LaterName + "."), DNSQueryClasses.IN, TimeSpan.FromMinutes(1), IPv4Address.Parse(LaterAddress)));

            var later = await csms.Node.QueryDNS(
                                  stationAtTheCSMS!,
                                  LaterName,
                                  [ "A" ],
                                  ServerId:        Ours,
                                  RequestTimeout:  Waiting
                              );

            Assert.That(later.Status, Is.EqualTo(GenericStatus.Accepted),
                        $"The station did not resolve '{LaterName}': {later.StatusInfo?.ReasonCode} {later.StatusInfo?.AdditionalInfo} {later.Error}{Story(station, csms, nameServer)}");

            Assert.That(later.Answers.Select(answer => answer.Value), Is.EquivalentTo(new[] { LaterAddress }),
                        $"'{LaterName}' was not answered as the test's name server answers it now.");

            #endregion

            #region 7. What the station made of the server, as the CSMS reads it

            if (Transport is "SSH" or "TLS")
            {

                var judged = await csms.Node.GetVariables(
                                       stationAtTheCSMS!,
                                       Transport == "SSH"
                                           ? [ new GetVariableData(new Component("DNSServerController", Ours), new Variable("SSHStatus")),
                                               new GetVariableData(new Component("DNSServerController", Ours), new Variable("SSHHostKeyFingerprint")) ]
                                           : [ new GetVariableData(new Component("DNSServerController", Ours), new Variable("CertificateStatus")),
                                               new GetVariableData(new Component("DNSServerController", Ours), new Variable("CertificateFingerprint")) ]
                                   );

                var said = judged.Results.Select(result => result.AttributeValue ?? "").ToArray();

                Assert.That(said, Is.EqualTo(new[] { "Accepted", pin }).IgnoreCase,
                            $"The station does not say it believed the test's name server as it was pinned.{Story(station, csms, nameServer)}");

            }

            #endregion

        }

        #endregion


        #region NTS(Source)

        /// <summary>
        /// The CSMS reads the complete Device Model of the station, and finds
        /// in NTPController, NTPClientGroupController and NTPClientController
        /// the groups of time servers the station was given.
        /// </summary>
        /// <param name="Source">How the station was given them: by C#, or by its configuration file.</param>
        [TestCase(ByCode)]
        [TestCase(FromFile)]
        public async Task NTS(String Source)
        {

            #region The station: told by C#, or by its file

            var station = await StartTheStation(
                                    "cs-nts",
                                    Source == FromFile
                                        ? [ new JProperty("nts", NTSSectionOfTheFile) ]
                                        : [ new JProperty("nts", TestParties.NoTimeServers) ]
                                );

            if (Source == ByCode)
            {

                Assert.That(station.TryUpdateNTSConfiguration(station.LegalTime,
                                                              LegalGroupInCode.ToJSON(),
                                                              out var error,
                                                              out var notSaved),
                            Is.True,
                            $"The station did not take its legal time servers: {error}{(notSaved ? " (not saved)" : "")}");

                Assert.That(station.TryAddNTSGroup("local",
                                                   null,
                                                   out var local,
                                                   out error,
                                                   out notSaved),
                            Is.True,
                            $"The station did not add the group 'local': {error}{(notSaved ? " (not saved)" : "")}");

                Assert.That(station.TryUpdateNTSConfiguration(local,
                                                              LocalGroupInCode.ToJSON(),
                                                              out error,
                                                              out notSaved),
                            Is.True,
                            $"The station did not take the time servers of the group 'local': {error}{(notSaved ? " (not saved)" : "")}");

            }

            #endregion

            await Connect(station);

            var deviceModel = await ReadTheDeviceModel(station);

            #region The groups: NTPController

            Assert.Multiple(() => {

                Expect(deviceModel, "NTPController", null, "ClientGroups", "legal,local");

            });

            #endregion

            #region The legal group: NTPClientGroupController[legal]

            Assert.Multiple(() => {

                Expect(deviceModel, "NTPClientGroupController", "legal", "Enabled",             "false");
                Expect(deviceModel, "NTPClientGroupController", "legal", "Clients",             "ptb-1,ptb-2,ptb-3");
                Expect(deviceModel, "NTPClientGroupController", "legal", "MinServers",          "2");
                Expect(deviceModel, "NTPClientGroupController", "legal", "MaxDeviation",        "0.25");
                Expect(deviceModel, "NTPClientGroupController", "legal", "MinInterval",         "900");
                Expect(deviceModel, "NTPClientGroupController", "legal", "MaxInterval",         "900");
                Expect(deviceModel, "NTPClientGroupController", "legal", "Timeout",             "2.5");
                Expect(deviceModel, "NTPClientGroupController", "legal", "ErrorLogging",        "3");
                Expect(deviceModel, "NTPClientGroupController", "legal", "MaxErrors",           "7");
                Expect(deviceModel, "NTPClientGroupController", "legal", "LegalTimeAuthority",  "PTB");
                Expect(deviceModel, "NTPClientGroupController", "legal", "LegalTimeTolerance",  "1.5");
                Expect(deviceModel, "NTPClientGroupController", "legal", "LegalTimeMaxAge",     "3600");

            });

            #endregion

            #region The legal group's servers: NTPClientController[ptb-*]

            Assert.Multiple(() => {

                Expect(deviceModel, "NTPClientController", "ptb-1", "Enabled",          "true");
                Expect(deviceModel, "NTPClientController", "ptb-1", "ServerURL",        "ptbtime1.example.test");
                Expect(deviceModel, "NTPClientController", "ptb-1", "NTSKEServerPort",  "4460");
                Expect(deviceModel, "NTPClientController", "ptb-1", "ServerPort",       "123");
                Expect(deviceModel, "NTPClientController", "ptb-1", "Priority",         "0");
                Expect(deviceModel, "NTPClientController", "ptb-1", "Mode",             "NTS");

                Expect(deviceModel, "NTPClientController", "ptb-2", "Enabled",          "true");
                Expect(deviceModel, "NTPClientController", "ptb-2", "ServerURL",        "ptbtime2.example.test");
                Expect(deviceModel, "NTPClientController", "ptb-2", "NTSKEServerPort",  "4461");
                Expect(deviceModel, "NTPClientController", "ptb-2", "ServerPort",       "1123");
                Expect(deviceModel, "NTPClientController", "ptb-2", "Priority",         "1");
                Expect(deviceModel, "NTPClientController", "ptb-2", "Mode",             "NTS");

                Expect(deviceModel, "NTPClientController", "ptb-3", "Enabled",          "false");
                Expect(deviceModel, "NTPClientController", "ptb-3", "ServerURL",        "ptbtime3.example.test");
                Expect(deviceModel, "NTPClientController", "ptb-3", "Priority",         "2");
                Expect(deviceModel, "NTPClientController", "ptb-3", "Mode",             "NTS");

            });

            #endregion

            #region The group 'local': NTPClientGroupController[local], NTPClientController[local-1]

            Assert.Multiple(() => {

                Expect(deviceModel, "NTPClientGroupController", "local", "Enabled",             "false");
                Expect(deviceModel, "NTPClientGroupController", "local", "Clients",             "local-1");
                Expect(deviceModel, "NTPClientGroupController", "local", "MinServers",          "1");

                // The variables of legal time exist in the legal group only.
                Assert.That(deviceModel.Keys.Where(key => key is { Component: "NTPClientGroupController", Instance: "local" } &&
                                                          key.Variable.StartsWith("LegalTime", StringComparison.Ordinal)),
                            Is.Empty,
                            "The group 'local' shows variables of legal time.");

                Expect(deviceModel, "NTPClientController",      "local-1", "Enabled",          "true");
                Expect(deviceModel, "NTPClientController",      "local-1", "ServerURL",        "time.local.example.test");
                Expect(deviceModel, "NTPClientController",      "local-1", "NTSKEServerPort",  "14460");
                Expect(deviceModel, "NTPClientController",      "local-1", "ServerPort",       "10123");
                Expect(deviceModel, "NTPClientController",      "local-1", "Mode",             "NTS");

                // No time server beyond the four.
                Assert.That(deviceModel.Keys.Where(key => key.Component == "NTPClientController").
                                             Select(key => key.Instance).
                                             Distinct(),
                            Is.EquivalentTo(new[] { "ptb-1", "ptb-2", "ptb-3", "local-1" }),
                            "The Device Model shows other time servers than the station was given.");

            });

            #endregion

            #region ...and what the station's groups themselves are

            Assert.Multiple(() => {

                Assert.That(station.NTSGroups.Select(group => group.Id),  Is.EqualTo(new[] { "legal", "local" }));
                Assert.That(station.NTSGroups.Any(group => group.Enabled), Is.False, "A group of time servers is switched on.");
                Assert.That(station.NTSGroupOf("legal")?.ServerIds,        Is.EqualTo(new[] { "ptb-1", "ptb-2", "ptb-3" }));
                Assert.That(station.NTSGroupOf("local")?.ServerIds,        Is.EqualTo(new[] { "local-1" }));

            });

            #endregion

        }

        #endregion


        #region DNS: in code, and in the file

        // Pins of servers nobody will ever ask: well-formed, and made up.
        private static readonly String CertificatePinA  = HexPin("certificate A");
        private static readonly String CertificatePinB  = HexPin("certificate B");
        private static readonly String RootPin          = HexPin("root");
        private static readonly String HostKeyPin       = SSHPin("host key");
        private static readonly String HostCAPin        = SSHPin("host CA");

        private static String HexPin(String Of)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Of))).ToLowerInvariant();

        private static String SSHPin(String Of)
            => "SHA256:" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Of))).TrimEnd('=');


        /// <summary>
        /// The name resolution of the station, as C# says it: encrypted only -
        /// two name servers over TLS, one pinned and one trusted on first use
        /// within a group of roots, and one over SSH.
        /// </summary>
        private static DNSConfiguration DNSConfigurationInCode
        {
            get
            {

                var tls   = new DNSServerConfig(IPv4Address.Parse("203.0.113.53"),  IPPort.Parse( 853), DNSTransport.TLS, TimeSpan.FromSeconds(2));
                var tofu  = new DNSServerConfig(IPv4Address.Parse("192.0.2.153"),   IPPort.Parse(8853), DNSTransport.TLS);
                var ssh   = new DNSServerConfig(IPv4Address.Parse("198.51.100.53"), IPPort.Parse(2222), DNSTransport.SSH);

                return new (
                           Enabled:          true,
                           Servers:          [ tls, tofu, ssh ],
                           ServerIds:        [ "ns-tls", "ns-tofu", "ns-ssh" ],
                           Pins:             new Dictionary<DNSServerConfig, ServerPins> {
                                                 [tls]  = new ServerPins([ CertificatePinA, CertificatePinB ], [ RootPin ], PinMismatch.Record),
                                                 [tofu] = new ServerPins([], [], PinMismatch.Refuse, TrustOnFirstUse.Root, RootGroup)
                                             },
                           SSH:              new Dictionary<DNSServerConfig, NTSServerSSH> {
                                                 [ssh]  = new NTSServerSSH(Port:         IPPort.Parse(2222),
                                                                           User:         User_Id.Parse("dns-cs"),
                                                                           HostKeyPins:  [ HostKeyPin ],
                                                                           HostCAs:      [ HostCAPin ],
                                                                           OnMismatch:   PinMismatch.Record)
                                             },
                           QueryTimeout:     TimeSpan.FromSeconds(3.5),
                           RecursionDesired: false,
                           UseCache:         false,
                           DnssecOK:         true,
                           FollowCNAMEs:     true,
                           MaxCNAMEFollows:  7,
                           MaxRetries:       4,
                           EncryptedOnly:    true
                       );

            }
        }

        /// <summary>
        /// The same, as the "dns" section of the configuration file says it -
        /// written by hand, as an operator would.
        /// </summary>
        private static JObject DNSSectionOfTheFile

            => JObject.Parse($$"""
                   {
                       "enabled":              true,
                       "servers": [
                           {
                               "id":                       "ns-tls",
                               "address":                  "203.0.113.53",
                               "port":                     853,
                               "transport":                "TLS",
                               "queryTimeoutSeconds":      2,
                               "certificateFingerprints":  [ "{{CertificatePinA}}", "{{CertificatePinB}}" ],
                               "rootFingerprint":          "{{RootPin}}",
                               "onMismatch":               "record"
                           },
                           {
                               "id":                       "ns-tofu",
                               "address":                  "192.0.2.153",
                               "port":                     8853,
                               "transport":                "TLS",
                               "trustOnFirstUse":          "root",
                               "rootGroup":                "{{RootGroup}}"
                           },
                           {
                               "id":                       "ns-ssh",
                               "address":                  "198.51.100.53",
                               "port":                     2222,
                               "transport":                "SSH",
                               "ssh": {
                                   "port":                 2222,
                                   "user":                 "dns-cs",
                                   "hostKeyPins":          [ "{{HostKeyPin}}" ],
                                   "hostCAs":              [ "{{HostCAPin}}" ],
                                   "onMismatch":           "record"
                               }
                           }
                       ],
                       "queryTimeoutSeconds":  3.5,
                       "recursionDesired":     false,
                       "useCache":             false,
                       "dnssecOK":             true,
                       "followCNAMEs":         true,
                       "maxCNAMEFollows":      7,
                       "maxRetries":           4,
                       "encryptedOnly":        true
                   }
                   """);

        #endregion

        #region NTS: in code, and in the file

        /// <summary>
        /// The legal group of time servers, as C# says it: switched off, so
        /// that none of them is ever asked.
        /// </summary>
        private static NTSConfiguration LegalGroupInCode

            => new (
                   Enabled:             false,
                   Timeout:             TimeSpan.FromSeconds(2.5),
                   CheckEvery:          TimeSpan.FromSeconds(900),
                   LegalTimeAuthority:  "PTB",
                   LegalTimeTolerance:  TimeSpan.FromSeconds(1.5),
                   LegalTimeMaxAge:     TimeSpan.FromSeconds(3600),
                   Servers:             [
                                            new NTSServerConfiguration(DomainName.Parse("ptbtime1.example.test"), Priority: 0, NTSKEPort: IPPort.Parse(4460), NTPPort: IPPort.Parse( 123), Id: "ptb-1"),
                                            new NTSServerConfiguration(DomainName.Parse("ptbtime2.example.test"), Priority: 1, NTSKEPort: IPPort.Parse(4461), NTPPort: IPPort.Parse(1123), Id: "ptb-2"),
                                            new NTSServerConfiguration(DomainName.Parse("ptbtime3.example.test"), Priority: 2, Enabled: false,                                                Id: "ptb-3")
                                        ],
                   MinServers:          2,
                   MaxDeviation:        TimeSpan.FromSeconds(0.25),
                   ErrorLogging:        3,
                   MaxErrors:           7
               );

        /// <summary>
        /// A second group, "local", as C# says it: switched off as well.
        /// </summary>
        private static NTSConfiguration LocalGroupInCode

            => new (
                   Enabled:     false,
                   Servers:     [
                                    new NTSServerConfiguration(DomainName.Parse("time.local.example.test"), NTSKEPort: IPPort.Parse(14460), NTPPort: IPPort.Parse(10123), Id: "local-1")
                                ],
                   MinServers:  1
               );

        /// <summary>
        /// The same, as the "nts" section of the configuration file says it -
        /// written by hand, as an operator would.
        /// </summary>
        private static JObject NTSSectionOfTheFile

            => JObject.Parse("""
                   {
                       "groups": {
                           "legal": {
                               "enabled":                    false,
                               "timeoutSeconds":             2.5,
                               "checkEverySeconds":          900,
                               "legalTimeAuthority":         "PTB",
                               "legalTimeToleranceSeconds":  1.5,
                               "legalTimeMaxAgeSeconds":     3600,
                               "minServers":                 2,
                               "maxDeviationSeconds":        0.25,
                               "errorLogging":               3,
                               "maxErrors":                  7,
                               "servers": [
                                   { "id": "ptb-1", "hostname": "ptbtime1.example.test", "priority": 0, "ntsKEPort": 4460, "ntpPort":  123 },
                                   { "id": "ptb-2", "hostname": "ptbtime2.example.test", "priority": 1, "ntsKEPort": 4461, "ntpPort": 1123 },
                                   { "id": "ptb-3", "hostname": "ptbtime3.example.test", "priority": 2, "enabled": false }
                               ]
                           },
                           "local": {
                               "enabled":     false,
                               "minServers":  1,
                               "servers": [
                                   { "id": "local-1", "hostname": "time.local.example.test", "ntsKEPort": 14460, "ntpPort": 10123 }
                               ]
                           }
                       }
                   }
                   """);

        #endregion


        #region (private) NewStationDirectory(Purpose) / StartTheStation(Purpose, Sections) / StartTheStationIn(Directory, Sections)

        /// <summary>
        /// A directory of its own for the station of a test, taken away again
        /// after the test.
        /// </summary>
        private String NewStationDirectory(String Purpose)
        {

            var directory = TestParties.TemporaryDirectory(Purpose);

            nodeDirectories.Enqueue(directory);

            Directory.CreateDirectory(directory);

            return directory;

        }

        /// <summary>
        /// A charging station with a configuration file of exactly the given
        /// sections - its "nts" section included, which the usual directory
        /// of a node sets on its own - started.
        /// </summary>
        private Task<Station> StartTheStation(String       Purpose,
                                              JProperty[]  Sections)

            => StartTheStationIn(NewStationDirectory(Purpose), Sections);

        /// <summary>
        /// A charging station in the given directory - where a test may have
        /// put certificates into its store already - with a configuration
        /// file of exactly the given sections, started.
        /// </summary>
        private async Task<Station> StartTheStationIn(String       Directory,
                                                      JProperty[]  Sections)
        {

            var directory   = Directory;

            var configFile  = Path.Combine(directory, WWCPConfigFile.DefaultFileName);

            File.WriteAllText(configFile, new JObject(Sections.ToArray<Object>()).ToString());

            // A DNS client of the station's own: reconfiguring it must not
            // reconfigure the CSMS's.
            stationDNSClient = new DNSClient(
                                   SearchForIPv6DNSServers: false
                               );

            chargingStation = new Station(
                                  DNSClient:        stationDNSClient,
                                  HTTPPort:         TestPorts.Free(),
                                  NoKiosk:          true,
                                  AccountsPath:     Path.Combine(directory, "accounts"),
                                  ConfigFile:       new WWCPConfigFile(configFile),
                                  LogToConsole:     false,
                                  BridgeDebugLog:   false
                              );

            await chargingStation.Start();

            return chargingStation;

        }

        #endregion

        #region (private) Connect(Station)

        /// <summary>
        /// The station connects to the CSMS via OCPP/JSON over a WebSocket,
        /// signing in with a password, and is accepted.
        /// </summary>
        private async Task Connect(Station Station)
        {

            var csms         = this.csms!;

            var login        = User_Id.Parse("cs-" + RandomExtensions.RandomString(8));
            var password     = RandomExtensions.RandomString(32);
            var description  = I18NString.Create($"{Station.Id} --(webSocket/password/json)--> {csms.OCPP.NodeId}");

            Assert.That(
                csms.WebSocketLogins.TrySetPasswordAuthentication(
                    Login:         login,
                    Password:      password,
                    GroupId:       null,
                    Description:   description,
                    Error:         out var error
                ),
                Is.True,
                error
            );

            Assert.That(
                Station.Connections.TryAddPasswordAuthentication(
                    Login:         login,
                    Password:      password,
                    Description:   description,
                    Id:            out var credentials,
                    Error:         out error
                ),
                Is.True,
                error
            );

            Assert.That(
                Station.Connections.TryAddConnection(
                    Description:        description,
                    URL:                URL.Parse($"ws://{login}@127.0.0.1:{csms.OCPPServerSettings.TCPPort}"),
                    ConnectionType:     "CSMS",
                    AutoConnect:        true,
                    AuthenticationId:   credentials,
                    CertificateId:      null,
                    Id:                 out var connection,
                    Error:              out error,
                    OCPPVersion:        null,
                    SshHostKey:         null,
                    SshTrust:           null,
                    ServerKeyPins:      null,
                    KeyPinTrust:        null,
                    Pins:               null,
                    HTTPVersion:        null,
                    Encoding:           formatJSON,
                    SignatureFormats:   null,
                    Identities:         null,
                    Inbound:            null,
                    RemoteNodeId:       null
                ),
                Is.True,
                error
            );

            await Until(() => StatusOf(Station, connection!) == ConnectionStatus.Connected, $"'{login}' connecting over webSocket", Station, csms);

            _ = Station.SendBootNotifications();

            await Until(() => RegistrationOf(Station) == "Accepted", $"'{login}' being accepted by the CSMS", Station, csms);

            // How the CSMS addresses the station: by the login it signed in with.
            stationAtTheCSMS = SourceRouting.To(NetworkingNode_Id.Parse(login.ToString()));

        }

        #endregion

        #region (private) ReadTheDeviceModel(Station)

        /// <summary>
        /// The CSMS reads the complete Device Model of the connected station:
        /// GetBaseReport(FullInventory), answered by NotifyReport.
        /// </summary>
        /// <returns>The actual value of every variable of the report, by component and variable.</returns>
        private async Task<IReadOnlyDictionary<DeviceModelKey, String>> ReadTheDeviceModel(Station Station)
        {

            var csms        = this.csms!;
            var requestId   = Random.Shared.Next(1, Int32.MaxValue);
            var reportData  = new ConcurrentQueue<ReportData>();
            var lastPart    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            protocols.OCPPv2_1.NetworkingNode.OnNotifyReportRequestReceivedDelegate Collect = (timestamp, sender, connection, Request, cancellationToken) => {

                if (Request.NotifyReportRequestId == requestId)
                {

                    foreach (var data in Request.ReportData)
                        reportData.Enqueue(data);

                    if (Request.ToBeContinued != true)
                        lastPart.TrySetResult();

                }

                return Task.CompletedTask;

            };

            csms.Node.OCPP.IN.OnNotifyReportRequestReceived += Collect;

            try
            {

                var response = await csms.Node.GetBaseReport(
                                         stationAtTheCSMS!,
                                         requestId,
                                         ReportBase.FullInventory
                                     );

                Assert.That(response.Status, Is.EqualTo(GenericDeviceModelStatus.Accepted),
                            $"The station would not report its Device Model: {response.Status} {response.StatusInfo?.ReasonCode}{Story(Station, csms)}");

                if (await Task.WhenAny(lastPart.Task, Task.Delay(Waiting)) != lastPart.Task)
                    Assert.Fail($"The Device Model did not reach the CSMS within {Waiting.TotalSeconds:F0} s.{Story(Station, csms)}");

            }
            finally
            {
                csms.Node.OCPP.IN.OnNotifyReportRequestReceived -= Collect;
            }

            var deviceModel = new Dictionary<DeviceModelKey, String>();

            foreach (var data in reportData)
            {

                var actual = data.VariableAttributes.FirstOrDefault(attribute => attribute.Type is null || attribute.Type == AttributeTypes.Actual);

                deviceModel[(data.Component.Name, data.Component.Instance, data.Variable.Name, data.Variable.Instance)] = actual?.Value ?? "";

            }

            // The complete Device Model, not only the parts these tests look at.
            var components = deviceModel.Keys.Select(key => key.Component).Distinct().ToArray();

            Assert.That(components, Is.SupersetOf(new[] { "DNSClientController", "NTPController", "ClockCtrlr", "SSHClientController" }),
                        $"The report is not the complete Device Model; it names: {String.Join(", ", components)}");

            return deviceModel;

        }

        #endregion

        #region (private) StartTheNameServer()

        /// <summary>
        /// A name server of the test's own - a WWCP node, as the station is -
        /// on the loopback address: DNS over UDP and TCP on ports the system
        /// chose, DNS over SSH on its SSH server, answering TestName.
        /// </summary>
        private async Task<NameServer> StartTheNameServer()
        {

            var directory   = TestParties.TemporaryDirectory("dns");

            nodeDirectories.Enqueue(directory);

            Directory.CreateDirectory(directory);

            var configFile  = Path.Combine(directory, WWCPConfigFile.DefaultFileName);

            File.WriteAllText(
                configFile,
                new JObject(
                    new JProperty("nts",        TestParties.NoTimeServers),
                    new JProperty(cloud.charging.open.DNSServer.DNSServerSettings.SectionName, new JObject(
                        new JProperty("listen",   "127.0.0.1"),
                        new JProperty("records",  new JArray($"{TestName}. 60 IN A {TestAddress}"))
                    ))
                ).ToString()
            );

            var server      = new NameServer(
                                  HTTPPort:          TestPorts.Free(),
                                  AccountsPath:      Path.Combine(directory, "accounts"),
                                  ConfigFile:        new WWCPConfigFile(configFile),
                                  CertificatesPath:  Path.Combine(directory, "certificates"),
                                  LogToConsole:      false,
                                  BridgeDebugLog:    false,
                                  SSH:               new SSHSettings(Enabled: true, Port: TestPorts.Free()),
                                  CommandLine:       settings => settings with { Port = IPPort.Zero }
                              );

            await server.Start();

            return server;

        }

        #endregion

        #region (private static) ServerVariable(Variable, Value) / TheCAIn(FullChain)

        /// <summary>
        /// A variable of the name server the CSMS adds.
        /// </summary>
        private static SetVariableData ServerVariable(String  Variable,
                                                      String  Value)

            => new (new Component("DNSServerController", Ours),
                    new Variable(Variable),
                    Value);

        /// <summary>
        /// The CA of a full chain, as PEM: its self-signed certificate.
        /// </summary>
        private static String TheCAIn(String FullChain)
        {

            var chain = new X509Certificate2Collection();

            chain.ImportFromPem(FullChain);

            return chain.First(certificate => certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData)).
                         ExportCertificatePem();

        }

        #endregion

        #region (private static) Expect(DeviceModel, Component, Instance, Variable, Value, VariableInstance = null) / Value(...)

        /// <summary>
        /// The actual value of a variable of the Device Model is the given one.
        /// </summary>
        private static void Expect(IReadOnlyDictionary<DeviceModelKey, String>  DeviceModel,
                                   String   Component,
                                   String?  Instance,
                                   String   Variable,
                                   String   Value,
                                   String?  VariableInstance = null)
        {

            var name = NameOf(Component, Instance, Variable, VariableInstance);

            if (!DeviceModel.TryGetValue((Component, Instance, Variable, VariableInstance), out var actual))
                Assert.Fail($"The Device Model has no {name}.");

            else
                Assert.That(actual, Is.EqualTo(Value), name);

        }

        /// <summary>
        /// The actual value of a variable of the Device Model.
        /// </summary>
        private static String Value(IReadOnlyDictionary<DeviceModelKey, String>  DeviceModel,
                                    String   Component,
                                    String?  Instance,
                                    String   Variable,
                                    String?  VariableInstance = null)
        {

            if (!DeviceModel.TryGetValue((Component, Instance, Variable, VariableInstance), out var actual))
                Assert.Fail($"The Device Model has no {NameOf(Component, Instance, Variable, VariableInstance)}.");

            return actual!;

        }

        private static String NameOf(String   Component,
                                     String?  Instance,
                                     String   Variable,
                                     String?  VariableInstance)

            => $"{Component}{(Instance is not null ? $"[{Instance}]" : "")}.{Variable}{(VariableInstance is not null ? $"[{VariableInstance}]" : "")}";

        #endregion

    }

}
