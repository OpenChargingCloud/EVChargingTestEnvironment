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

using System.Net;
using System.Net.Sockets;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;

using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.OCPPv2_1;
using cloud.charging.open.protocols.OCPPv2_1.CSMS;

using TimeServer  = cloud.charging.open.NTSServer.NTSServerNode;
using Station     = cloud.charging.open.ChargingStation.ChargingStation;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.DeviceModel
{

    public partial class CS_2_CSMS_DeviceModel
    {

        #region Data

        /// <summary>
        /// The CSMS configures the station over OCPP.
        /// </summary>
        public const String ByTheCSMS = "csms";

        /// <summary>
        /// How far the clock of the test's time server is put ahead: what the
        /// station must find, and could not find with any other time server.
        /// </summary>
        private static readonly TimeSpan  Shift            = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The group of time servers the test's server is given in, and its id there.
        /// </summary>
        private const String  OurGroup        = "ours";
        private const String  OurTimeServer   = "ours-1";

        /// <summary>
        /// The group of NetworkTimeRootCertificate roots the CSMS installs the time server's certificate in.
        /// </summary>
        private const String  TimeRootGroup   = "ourtime";

        private TimeServer?  timeServer;

        #endregion


        #region NTS_TimeFromOurOwnServer(Source)

        /// <summary>
        /// The station is given a group of time servers - its one server an
        /// NTSServerNode of the test's own on the loopback address, whose clock
        /// is put ahead by <see cref="Shift"/> - by C#, by its configuration
        /// file, or by the CSMS over OCPP. The CSMS reads the complete Device
        /// Model and finds the group in it, then asks the station to take a
        /// round of its time (SyncNetworkTime): the result the station sends
        /// (NotifyNetworkTimeResult) is the time of the test's server, by NTS,
        /// shifted as it was shifted - and the server says it was asked.
        /// </summary>
        /// <param name="Source">How the station was given its time server: by C#, by its configuration file, or by the CSMS.</param>
        [TestCase(ByCode)]
        [TestCase(FromFile)]
        [TestCase(ByTheCSMS)]
        public async Task NTS_TimeFromOurOwnServer(String Source)
        {

            var csms = this.csms!;

            #region The time server of the test: its clock ahead, its certificate self-signed for 127.0.0.1

            timeServer = await StartTheTimeServer();

            timeServer.Clock.Step(Shift, 0);

            var (certificatePEM, pin) = TheCertificateOf(timeServer);

            var ntsKEPort = timeServer.Settings.NTSKEPort;
            var ntpPort   = timeServer.Settings.NTPPort;

            #endregion

            #region The station: given the time server by C#, by its file, or later by the CSMS

            var directory = NewStationDirectory("cs-time");
            Station station;

            switch (Source)
            {

                case ByCode:

                    station = await StartTheStationIn(directory, [ new JProperty("nts", TestParties.NoTimeServers) ]);

                    ImportTheTimeServersRoot(station.Certificates, certificatePEM);

                    Assert.That(station.TryAddNTSGroup(OurGroup, null, out var group, out var error, out var notSaved),
                                Is.True,
                                $"The station did not add the group '{OurGroup}': {error}{(notSaved ? " (not saved)" : "")}");

                    Assert.That(station.TryUpdateNTSConfiguration(group,
                                                                  new NTSConfiguration(
                                                                      Enabled:     true,
                                                                      MinServers:  1,
                                                                      Servers:     [
                                                                                       new NTSServerConfiguration(DomainName.Parse("127.0.0.1"),
                                                                                                                  NTSKEPort:  ntsKEPort,
                                                                                                                  NTPPort:    ntpPort,
                                                                                                                  Pins:       new ServerPins([ pin ], []),
                                                                                                                  Id:         OurTimeServer)
                                                                                   ]
                                                                  ).ToJSON(),
                                                                  out error,
                                                                  out notSaved),
                                Is.True,
                                $"The station did not take its time server: {error}{(notSaved ? " (not saved)" : "")}");

                    break;


                case FromFile:

                    // Into the store the station will open, before it opens it.
                    ImportTheTimeServersRoot(new CertificateStore(Path.Combine(directory, CertificatesConfiguration.DefaultDirectory), new EventLog()),
                                             certificatePEM);

                    station = await StartTheStationIn(directory, [
                                  new JProperty("nts", JObject.Parse($$"""
                                      {
                                          "groups": {
                                              "legal": {
                                                  "enabled":  false
                                              },
                                              "{{OurGroup}}": {
                                                  "enabled":     true,
                                                  "minServers":  1,
                                                  "servers": [
                                                      {
                                                          "id":                      "{{OurTimeServer}}",
                                                          "hostname":                "127.0.0.1",
                                                          "ntsKEPort":               {{ntsKEPort.ToUInt16()}},
                                                          "ntpPort":                 {{ntpPort.  ToUInt16()}},
                                                          "certificateFingerprint":  "{{pin}}"
                                                      }
                                                  ]
                                              }
                                          }
                                      }
                                      """))
                              ]);

                    break;


                case ByTheCSMS:
                    station = await StartTheStationIn(directory, [ new JProperty("nts", TestParties.NoTimeServers) ]);
                    break;


                default:
                    throw new ArgumentException($"'{Source}' is no way of configuring a station these tests know.", nameof(Source));

            }

            #endregion

            #region The CSMS reads the complete Device Model - and gives the station its time server over OCPP, where it is the one to

            await Connect(station);

            var deviceModel = await ReadTheDeviceModel(station);

            if (Source == ByTheCSMS)
            {

                Assert.That(Value(deviceModel, "NTPController", null, "ClientGroups").Split(','), Does.Not.Contain(OurGroup));

                // The root of the time server, for time servers of the group TimeRootGroup alone.
                var installed = await csms.Node.InstallCertificate(
                                          stationAtTheCSMS!,
                                          InstallCertificateUse.NetworkTimeRootCertificate,
                                          protocols.OCPP.Certificate.Parse(certificatePEM),
                                          protocols.OCPPv2_1.CertificateGroup.Parse(TimeRootGroup)
                                      );

                Assert.That(installed.Status, Is.EqualTo(InstallCertificateStatus.Accepted),
                            $"The station did not take the root of the time server: {installed.StatusInfo?.ReasonCode} {installed.StatusInfo?.AdditionalInfo}{Story(station, csms)}");

                // A new group and a new server in it: all or nothing.
                var changed = await csms.Node.SetVariables(
                                        stationAtTheCSMS!,
                                        [
                                            new SetVariableData(new Component("NTPController"),                           new Variable("ClientGroups"),     $"legal,{OurGroup}"),
                                            new SetVariableData(new Component("NTPClientGroupController", OurGroup),      new Variable("Clients"),          OurTimeServer),
                                            new SetVariableData(new Component("NTPClientGroupController", OurGroup),      new Variable("MinServers"),       "1"),
                                            new SetVariableData(new Component("NTPClientGroupController", OurGroup),      new Variable("Enabled"),          "true"),
                                            new SetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("ServerURL"),        "127.0.0.1"),
                                            new SetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("ServerPort"),       ntpPort.  ToString()),
                                            new SetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("NTSKEServerPort"),  ntsKEPort.ToString()),
                                            new SetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("CertificatePins"),  pin),
                                            new SetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("RootCAs"),          TimeRootGroup)
                                        ],
                                        DataConsistencyModel: DataConsistencyModel.ACID
                                    );

                Assert.That(changed.SetVariableResults.Select(result => $"{result.Component.Name}[{result.Component.Instance}].{result.Variable.Name}: {result.AttributeStatus} {result.AttributeStatusInfo?.ReasonCode} {result.AttributeStatusInfo?.AdditionalInfo}".TrimEnd()),
                            Has.All.Contains(": Accepted"),
                            $"The station was not given the test's time server.{Story(station, csms)}");

                deviceModel = await ReadTheDeviceModel(station);

            }

            #endregion

            #region ...and finds the time server in it, as it was given

            Assert.Multiple(() => {

                Expect(deviceModel, "NTPController",            null,          "ClientGroups",     $"legal,{OurGroup}");

                Expect(deviceModel, "NTPClientGroupController", "legal",       "Enabled",          "false");

                Expect(deviceModel, "NTPClientGroupController", OurGroup,      "Enabled",          "true");
                Expect(deviceModel, "NTPClientGroupController", OurGroup,      "Clients",          OurTimeServer);
                Expect(deviceModel, "NTPClientGroupController", OurGroup,      "MinServers",       "1");

                Expect(deviceModel, "NTPClientController",      OurTimeServer, "Enabled",          "true");
                Expect(deviceModel, "NTPClientController",      OurTimeServer, "ServerURL",        "127.0.0.1");
                Expect(deviceModel, "NTPClientController",      OurTimeServer, "ServerPort",       ntpPort.  ToString());
                Expect(deviceModel, "NTPClientController",      OurTimeServer, "NTSKEServerPort",  ntsKEPort.ToString());
                Expect(deviceModel, "NTPClientController",      OurTimeServer, "Mode",             "NTS");
                Expect(deviceModel, "NTPClientController",      OurTimeServer, "RootCAs",          Source == ByTheCSMS ? TimeRootGroup : "");

                Assert.That(Value(deviceModel, "NTPClientController", OurTimeServer, "CertificatePins"), Is.EqualTo(pin).IgnoreCase,
                            $"NTPClientController[{OurTimeServer}].CertificatePins");

            });

            #endregion

            #region The CSMS asks for a round of the group's time - and is told the time of the test's server

            var exchanges   = timeServer.Host.Metrics.NTSKEResponsesSent;
            var answers     = timeServer.Host.Metrics.NTPResponsesSent;

            var requestId   = Random.Shared.Next(1, Int32.MaxValue);
            var result      = new TaskCompletionSource<protocols.OCPPv2_1.CS.NotifyNetworkTimeResultRequest>(TaskCreationOptions.RunContinuationsAsynchronously);

            protocols.OCPPv2_1.NetworkingNode.OnNotifyNetworkTimeResultRequestReceivedDelegate told = (timestamp, sender, connection, request, cancellationToken) => {

                if (request.NetworkTimeRequestId == requestId)
                    result.TrySetResult(request);

                return Task.CompletedTask;

            };

            csms.Node.OCPP.IN.OnNotifyNetworkTimeResultRequestReceived += told;

            try
            {

                var asked = await csms.Node.SyncNetworkTime(stationAtTheCSMS!, requestId, OurGroup);

                Assert.That(asked.Status, Is.EqualTo(GenericStatus.Accepted),
                            $"The station would not take a round of the time of '{OurGroup}': {asked.StatusInfo?.ReasonCode} {asked.StatusInfo?.AdditionalInfo}{Story(station, csms, timeServer)}");

                if (await Task.WhenAny(result.Task, Task.Delay(Waiting)) != result.Task)
                    Assert.Fail($"The station did not tell the CSMS its round within {Waiting.TotalSeconds:F0} s.{Story(station, csms, timeServer)}");

            }
            finally
            {
                csms.Node.OCPP.IN.OnNotifyNetworkTimeResultRequestReceived -= told;
            }

            var round = result.Task.Result.Round;

            Assert.That(round, Is.Not.Null, "The result of the round says nothing of a round.");

            Assert.Multiple(() => {

                Assert.That(round!.OK,       Is.True,                $"The round failed: {round.Error}{Story(station, timeServer)}");
                Assert.That(round.Group,     Is.EqualTo(OurGroup));
                Assert.That(round.Answered,  Is.EqualTo(1),          "Not the one server of the group answered.");

                // The time of the test's server, not that of any other: off by the shift.
                Assert.That(round.Offset.HasValue ? Math.Abs((Double) round.Offset.Value) : (Double?) null,
                            Is.EqualTo(Shift.TotalSeconds).Within(0.5),
                            $"The offset found is {round.Offset} s, where the test's server is {Shift.TotalSeconds} s ahead.");

                // ...asked by NTS: a key exchange with it, and an NTP request answered.
                Assert.That(timeServer.Host.Metrics.NTSKEResponsesSent, Is.GreaterThan(exchanges), "The test's time server was asked for no key exchange.");
                Assert.That(timeServer.Host.Metrics.NTPResponsesSent,   Is.GreaterThan(answers),   "The test's time server answered no NTP request.");

            });

            #endregion

            #region What the station made of the round, as the CSMS reads it

            var said = await csms.Node.GetVariables(
                                 stationAtTheCSMS!,
                                 [
                                     new GetVariableData(new Component("NTPClientGroupController", OurGroup),      new Variable("LastOffset")),
                                     new GetVariableData(new Component("NTPClientGroupController", OurGroup),      new Variable("ErrorsInARow")),
                                     new GetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("Problem")),
                                     new GetVariableData(new Component("NTPClientController",      OurTimeServer), new Variable("CertificateFingerprint"))
                                 ]
                             );

            var values = said.Results.Select(result => result.AttributeValue ?? "").ToArray();

            Assert.Multiple(() => {

                Assert.That(Decimal.TryParse(values[0], NumberStyles.Number, CultureInfo.InvariantCulture, out var lastOffset) ? Math.Abs((Double) lastOffset) : (Double?) null,
                            Is.EqualTo(Shift.TotalSeconds).Within(0.5),
                            $"NTPClientGroupController[{OurGroup}].LastOffset is '{values[0]}'.");

                Assert.That(values[1], Is.EqualTo("0"),            $"NTPClientGroupController[{OurGroup}].ErrorsInARow");
                Assert.That(values[2], Is.EqualTo("false"),        $"NTPClientController[{OurTimeServer}].Problem");
                Assert.That(values[3], Is.EqualTo(pin).IgnoreCase, $"NTPClientController[{OurTimeServer}].CertificateFingerprint: the station did not believe the certificate it was given.");

            });

            #endregion

        }

        #endregion


        #region (private) StartTheTimeServer()

        /// <summary>
        /// An NTSServerNode of the test's own on the loopback address: NTS-KE
        /// on a free TCP port, NTP on a free UDP port, its name 127.0.0.1 -
        /// which its self-signed certificate is made for, and which the NTP
        /// server it names in its key exchange is.
        /// </summary>
        private async Task<TimeServer> StartTheTimeServer()
        {

            var directory   = TestParties.TemporaryDirectory("nts");

            nodeDirectories.Enqueue(directory);

            Directory.CreateDirectory(directory);

            var configFile  = Path.Combine(directory, WWCPConfigFile.DefaultFileName);

            File.WriteAllText(
                configFile,
                new JObject(
                    new JProperty("nts",  TestParties.NoTimeServers),
                    new JProperty(cloud.charging.open.NTSServer.TimeServerSettings.SectionName, new JObject(
                        new JProperty("listen",     "127.0.0.1"),
                        new JProperty("ntsKEPort",  TestPorts.Free().ToUInt16()),
                        new JProperty("ntpPort",    FreeUDPPort()),
                        new JProperty("hostname",   "127.0.0.1")
                    ))
                ).ToString()
            );

            var server      = new TimeServer(
                                  HTTPPort:          TestPorts.Free(),
                                  AccountsPath:      Path.Combine(directory, "accounts"),
                                  ConfigFile:        new WWCPConfigFile(configFile),
                                  CertificatesPath:  Path.Combine(directory, "certificates"),
                                  LogToConsole:      false,
                                  BridgeDebugLog:    false
                              );

            await server.Start();

            return server;

        }

        /// <summary>
        /// A UDP port nobody was listening on a moment ago.
        /// </summary>
        private static UInt16 FreeUDPPort()
        {
            using var udp = new UdpClient(new IPEndPoint(System.Net.IPAddress.Loopback, 0));
            return (UInt16) ((IPEndPoint) udp.Client.LocalEndPoint!).Port;
        }

        #endregion

        #region (private static) TheCertificateOf(TimeServer) / ImportTheTimeServersRoot(Store, CertificatePEM)

        /// <summary>
        /// The self-signed certificate the time server shows in its key
        /// exchange, as PEM, and its SHA-256 fingerprint.
        /// </summary>
        private static (String PEM, String Pin) TheCertificateOf(TimeServer Server)
        {

            var pem          = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Server.ConfigFile.Path)!,
                                                             TimeServer.DefaultDirectory,
                                                             cloud.charging.open.NTSServer.NTSKETLSIdentity.SelfSignedFileName));

            var end          = "-----END CERTIFICATE-----";
            var certificate  = pem[..(pem.IndexOf(end, StringComparison.Ordinal) + end.Length)];

            using var x509   = X509Certificate2.CreateFromPem(certificate);

            return (certificate, Convert.ToHexString(SHA256.HashData(x509.RawData)).ToLowerInvariant());

        }

        /// <summary>
        /// The time server's certificate, as a root for time servers.
        /// </summary>
        private static void ImportTheTimeServersRoot(CertificateStore  Store,
                                                     String            CertificatePEM)

            => Assert.That(Store.Import(System.Text.Encoding.ASCII.GetBytes(CertificatePEM), CertificateKind.TLSRoot, null, "the test's time server",
                                        [ CertificateUsages.NTS ], out _, out var error),
                           Is.True, error);

        #endregion

        #region (private) StopTheTimeServer()

        private async Task StopTheTimeServer()
        {

            if (timeServer is not null)
            {
                await timeServer.Stop();
                await timeServer.DisposeAsync();
            }

            timeServer = null;

        }

        #endregion

    }

}
