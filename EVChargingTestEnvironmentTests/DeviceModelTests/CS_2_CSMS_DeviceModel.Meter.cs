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

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;

using cloud.charging.open.ChargingStation;
using cloud.charging.open.ChargingStation.Meters;
using cloud.charging.open.EnergyMeters.ModbusTLS;

using Station  = cloud.charging.open.ChargingStation.ChargingStation;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.DeviceModel
{

    public partial class CS_2_CSMS_DeviceModel
    {

        #region Data

        /// <summary>
        /// The register of the meter mode, which a role that may write what is
        /// commanded may write, and a role that may only read may not.
        /// </summary>
        private static readonly Int32  MeterModeRegister  = SunSpecMeterMap.Addr(SunSpecMeterMap.OffMeterMeterMode);

        /// <summary>
        /// The EVSE whose meter is read.
        /// </summary>
        private const           Byte   MeterEVSE          = 1;

        private ModbusTLSEnergyMeter?  meter;
        private String?                meterPKI;

        #endregion


        #region Meter_ModbusTLS(Source)

        /// <summary>
        /// The station connects to the CSMS, which reads its complete Device
        /// Model; the meter of an EVSE is a ModbusTLSEnergyMeter, read by the
        /// station over Modbus/TLS. The station holds several client
        /// certificates of the meter's PKI, each with its SunSpec role: it
        /// reads as one that may only read, writes as one that may write what
        /// is commanded - and a write as the one that may only read is refused
        /// by the meter itself.
        /// </summary>
        /// <param name="Source">How the station was told about its meter and its client certificates: by C#, or by its configuration file.</param>
        [TestCase(ByCode)]
        [TestCase(FromFile)]
        public async Task Meter_ModbusTLS(String Source)
        {

            #region The meter, with the PKI of its own: a server certificate, and client certificates by role

            meterPKI = TestParties.TemporaryDirectory("meter-pki");
            nodeDirectories.Enqueue(meterPKI);

            await new ModbusPKI().BuildPKI(meterPKI, "EnergyMeter01");

            meter    = await StartTheMeter(meterPKI);

            #endregion

            #region The station: its client certificates, the meter's root, and its meter - told by C#, or by its file

            var directory  = NewStationDirectory("cs-meter");
            String readOnly, gridService, superAdmin;
            Station station;

            if (Source == FromFile)
            {

                // Into the store the station will open, before it opens it.
                var store    = new CertificateStore(Path.Combine(directory, CertificatesConfiguration.DefaultDirectory), new EventLog());

                readOnly     = ImportIdentity(store, meterPKI, SunSpecRoles.ReadOnly);
                gridService  = ImportIdentity(store, meterPKI, SunSpecRoles.GridService);
                superAdmin   = ImportIdentity(store, meterPKI, SunSpecRoles.SuperAdministrator);
                ImportMetersRoot(store, meterPKI);

                station      = await StartTheStationIn(directory, [
                                   new JProperty("nts",                             TestParties.NoTimeServers),
                                   new JProperty(cloud.charging.open.ChargingStation.Configuration.MetersConfiguration.SectionName,   new JArray(MeterEntry(readOnly, gridService)))
                               ]);

            }
            else
            {

                station      = await StartTheStationIn(directory, [ new JProperty("nts", TestParties.NoTimeServers) ]);

                readOnly     = ImportIdentity(station.Certificates, meterPKI, SunSpecRoles.ReadOnly);
                gridService  = ImportIdentity(station.Certificates, meterPKI, SunSpecRoles.GridService);
                superAdmin   = ImportIdentity(station.Certificates, meterPKI, SunSpecRoles.SuperAdministrator);
                ImportMetersRoot(station.Certificates, meterPKI);

                var (taken, error, _) = await station.UpdateMeterConfiguration(MeterEntry(readOnly, gridService));
                Assert.That(taken, Is.True, $"The station did not take its meter: {error}");

            }

            #endregion

            #region The CSMS reads the complete Device Model

            await Connect(station);

            var deviceModel = await ReadTheDeviceModel(station);

            Assert.That(deviceModel, Is.Not.Empty);

            #endregion

            #region The station holds the three client certificates, each with its role

            Assert.That(station.MeterIdentitiesJSON().ToString(), Does.Contain(readOnly).And.Contain(gridService).And.Contain(superAdmin),
                        "The station does not list its client certificates for meters.");

            #endregion

            #region It reads its meter over Modbus/TLS - as the certificate that may only read

            await Until(() => station.MeterOf(MeterEVSE)?.Reading is not null, $"the meter of EVSE {MeterEVSE} being read over Modbus/TLS", station, meter);

            Assert.That(station.MeterOf(MeterEVSE)!.Reading!.SerialNumber, Is.EqualTo(meter.SerialNumber), "The meter of the EVSE is another meter.");

            var read = await AskTheMeter(station, Read(40000, 2));

            Assert.Multiple(() => {
                Assert.That(read.Value<String>("outcome"),                                         Is.EqualTo("answered"),               read.ToString());
                Assert.That(read["identity"]?.Value<String>("role"),                                Is.EqualTo(SunSpecRoles.ReadOnly),    "The meter was not read as the certificate that may only read.");
                Assert.That(read["registers"]!.Select(register => register.Value<Int32>("value")),  Is.EqualTo(new[] { 0x5375, 0x6E53 }), "The meter does not begin with \"SunS\".");
            });

            #endregion

            #region It writes as the certificate that may write what is commanded

            var modeBefore  = await MeterModeOf(station);
            var otherMode   = modeBefore == (Int32) SunSpecMeterMode.Net ? (Int32) SunSpecMeterMode.ImportOnly : (Int32) SunSpecMeterMode.Net;

            var written     = await AskTheMeter(station, Write(MeterModeRegister, otherMode));

            Assert.Multiple(() => {
                Assert.That(written.Value<String>("outcome"),           Is.EqualTo("answered"),                 written.ToString());
                Assert.That(written["identity"]?.Value<String>("role"),  Is.EqualTo(SunSpecRoles.GridService),   "The meter was not written as the certificate that may write.");
            });

            Assert.That(await MeterModeOf(station), Is.EqualTo(otherMode), "The meter mode was not written.");

            #endregion

            #region As the certificate that may only read, the meter refuses the very same write

            var (switched, switchError, _) = await station.UpdateMeterConfiguration(MeterEntry(readOnly, readOnly));
            Assert.That(switched, Is.True, $"The station did not take its write certificate: {switchError}");

            var refused = await AskTheMeter(station, Write(MeterModeRegister, modeBefore));

            Assert.Multiple(() => {
                Assert.That(refused.Value<String>("outcome"),           Is.EqualTo("exception"),              refused.ToString());
                Assert.That(refused["identity"]?.Value<String>("role"),  Is.EqualTo(SunSpecRoles.ReadOnly),    "The write was not asked as the certificate that may only read.");
            });

            Assert.That(await MeterModeOf(station), Is.EqualTo(otherMode), "A certificate that may only read wrote the meter mode.");

            #endregion

            #region ...and as the super administrator, it is written back

            var (back, backError, _) = await station.UpdateMeterConfiguration(MeterEntry(readOnly, superAdmin));
            Assert.That(back, Is.True, $"The station did not take its write certificate: {backError}");

            var restored = await AskTheMeter(station, Write(MeterModeRegister, modeBefore));

            Assert.Multiple(() => {
                Assert.That(restored.Value<String>("outcome"),           Is.EqualTo("answered"),                       restored.ToString());
                Assert.That(restored["identity"]?.Value<String>("role"),  Is.EqualTo(SunSpecRoles.SuperAdministrator),  "The meter was not written as the super administrator.");
            });

            Assert.That(await MeterModeOf(station), Is.EqualTo(modeBefore), "The meter mode was not written back.");

            #endregion

        }

        #endregion


        #region (private) StartTheMeter(PKI)

        /// <summary>
        /// A ModbusTLSEnergyMeter on the loopback address: Modbus/TLS with the
        /// server certificate of the given PKI, letting in the client
        /// certificates of its issuing CA for clients.
        /// </summary>
        private async Task<ModbusTLSEnergyMeter> StartTheMeter(String PKI)
        {

            var directory  = NewNodeDirectory("em");
            var dataPath   = Path.GetDirectoryName(directory.ConfigFile.Path)!;
            var password   = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var serverPfx  = Path.Combine(dataPath, "meter.pfx");

            File.WriteAllBytes(serverPfx, WithKeyAndChain(PKI, "server", password));

            var energyMeter = new ModbusTLSEnergyMeter(
                                  SerialNumber:        "EM-" + RandomExtensions.RandomString(8),
                                  ServerPfxPath:       serverPfx,
                                  ServerPfxPassword:   password,
                                  ClientCACertPath:    Path.Combine(PKI, "issuing-clients-ca.crt"),
                                  ListenAddress:       System.Net.IPAddress.Loopback,
                                  ListenPort:          TestPorts.Free(),
                                  HTTPHostname:        IPv4Address.Localhost,
                                  HTTPPort:            TestPorts.Free(),
                                  DataPath:            dataPath,
                                  ConfigFile:          directory.ConfigFile,
                                  DNSClient:           dnsClient,
                                  LogKeepDays:         0,
                                  LogToConsole:        false,
                                  BridgeDebugLog:      false
                              );

            await energyMeter.Start();

            return energyMeter;

        }

        #endregion

        #region (private) MeterEntry(Read, Write)

        /// <summary>
        /// The "meters" entry of the EVSE: read over Modbus/TLS from the
        /// test's meter, as the given client certificates.
        /// </summary>
        private JObject MeterEntry(String  Read,
                                   String  Write)

            => new (
                   new JProperty("evse",        MeterEVSE),
                   new JProperty("url",         $"mbaps://127.0.0.1:{meter!.ListenPort.ToUInt16()}"),
                   new JProperty("unit",        1),
                   new JProperty("identities",  new JObject(
                       new JProperty("read",    Read),
                       new JProperty("write",   Write)
                   ))
               );

        #endregion

        #region (private) AskTheMeter(Station, Request) / MeterModeOf(Station) / Read(...) / Write(...)

        private async Task<JObject> AskTheMeter(Station        Station,
                                                ModbusRequest  Request)
        {

            var asked = Station.AskMeter(MeterEVSE, Request);

            Assert.That(asked, Is.Not.Null, $"The station has no meter on EVSE {MeterEVSE}.");

            return await asked!;

        }

        private async Task<Int32> MeterModeOf(Station Station)
        {

            var answer = await AskTheMeter(Station, Read(MeterModeRegister, 1));

            Assert.That(answer.Value<String>("outcome"), Is.EqualTo("answered"), answer.ToString());

            return answer["registers"]![0]!.Value<Int32>("value");

        }

        private static ModbusRequest Read(Int32 Address, Int32 Count)
            => Request(new JProperty("function", 3), new JProperty("address", Address), new JProperty("count", Count));

        private static ModbusRequest Write(Int32 Address, Int32 Value)
            => Request(new JProperty("function", 6), new JProperty("address", Address), new JProperty("value", Value));

        private static ModbusRequest Request(params JProperty[] Properties)
        {
            Assert.That(ModbusRequest.TryParse(new JObject(Properties), out var request, out var error), Is.True, error);
            return request!;
        }

        #endregion

        #region (private static) ImportIdentity(Store, PKI, Role) / ImportMetersRoot(Store, PKI) / WithKeyAndChain(PKI, Name, Password)

        /// <summary>
        /// The client certificate of the given role, with its key and its
        /// chain, as a TLS identity of the given store - and its id there.
        /// </summary>
        private static String ImportIdentity(CertificateStore  Store,
                                             String            PKI,
                                             String            Role)
        {

            Assert.That(Store.Import(WithKeyAndChain(PKI, $"client-{Role}", null), CertificateKind.TLSIdentity, null, $"meter {Role}", out var entry, out var error),
                        Is.True, error);

            return entry!.Id;

        }

        /// <summary>
        /// The root of the meter's PKI, as the root its certificate must chain to.
        /// </summary>
        private static void ImportMetersRoot(CertificateStore  Store,
                                             String            PKI)

            => Assert.That(Store.Import(File.ReadAllBytes(Path.Combine(PKI, "ca.crt")), CertificateKind.TLSRoot, null, "meters' root",
                                        [ Station.MeterCertificateUsage ], out _, out var error),
                           Is.True, error);

        /// <summary>
        /// A certificate of the PKI with its key and its chain, as PKCS#12.
        /// </summary>
        private static Byte[] WithKeyAndChain(String   PKI,
                                              String   Name,
                                              String?  Password)
        {

            using var leaf  = X509Certificate2.CreateFromPemFile(Path.Combine(PKI, $"{Name}.crt"),
                                                                 Path.Combine(PKI, $"{Name}.key"));

            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(Path.Combine(PKI, $"{Name}.chain.crt"));

            var bag = new X509Certificate2Collection { leaf };

            foreach (var certificate in chain)
                if (certificate.Thumbprint != leaf.Thumbprint)
                    bag.Add(certificate);

            return bag.Export(X509ContentType.Pkcs12, Password)!;

        }

        #endregion

        #region (private) RemoveTheMetersAuthorities()

        /// <summary>
        /// The CAs of the meter's PKI out of the Windows stores again, where
        /// the TLS of the meter put them.
        /// </summary>
        private void RemoveTheMetersAuthorities()
        {

            if (meterPKI is null || !Directory.Exists(meterPKI))
                return;

            InstalledAuthorities.Remove(
                new[] { "ca.crt", "issuing-device-ca.crt", "issuing-clients-ca.crt" }.
                    Select(fileName => Path.Combine(meterPKI, fileName)).
                    Where (File.Exists).
                    Select(X509CertificateLoader.LoadCertificateFromFile)
            );

        }

        #endregion

    }

}
