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

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.WebSockets;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;

using WWCPNode         = cloud.charging.open.protocols.WWCP.Node.WWCPNode;
using OCPPServingNode  = cloud.charging.open.protocols.OCPP.Node.OCPPServingNode;
using Station          = cloud.charging.open.ChargingStation.ChargingStation;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// ACS_2_CSMS_2_EMSP over WebSockets and mutual TLS: the station port of
    /// the CSMS speaks TLS with a certificate of a CA of the test's own, and
    /// lets in nothing but client certificates of that CA - security profile
    /// 3. The station signs in with its certificate and speaks OCPP 2.1; the
    /// EMSP connects to the same port, which hosts OCPI beside OCPP, with its
    /// certificate and speaks OCPI 2.3.0. Each variant says the encoding of
    /// both lines: JSON, or CBOR.
    /// </summary>
    /// <remarks>
    /// Who a client is, the CSMS takes from the common name of its
    /// certificate: "cs001" for the station, "DE-GDF" for the EMSP. Neither
    /// has a password. The station and the EMSP believe the test's CA as a
    /// TLS root of their own stores - the machine has never heard of it -,
    /// and the CSMS accepts the clients' chains to it. The CSMS's certificate
    /// is in its store before it is built, as is the key of every node: each
    /// made its own, and the test's CA signed what it asked for.
    /// </remarks>
    public abstract class ACS_2_CSMS_2_EMSP_WebSocket : ACS_2_CSMS_2_EMSP
    {

        #region Data

        private ECDsa?             testCAKey;
        private X509Certificate2?  testCA;
        private Boolean            theCSMSAcceptsTheTestCA;

        #endregion

        #region The test's CA

        /// <summary>
        /// A CA of the test's own. Its name is its own per test, as Windows
        /// caches chain building by issuer name.
        /// </summary>
        private X509Certificate2 TestCA
        {
            get
            {

                if (testCA is null)
                {

                    testCAKey    = ECDsa.Create(ECCurve.NamedCurves.nistP256);

                    var request  = new CertificateRequest($"CN=The CA of an end-to-end test {Guid.NewGuid()}", testCAKey, HashAlgorithmName.SHA256);

                    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                    request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

                    testCA       = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(365));

                }

                return testCA;

            }
        }

        /// <summary>
        /// What the test's CA says to the request of a certificate: signed,
        /// for 30 days, followed by the CA's own certificate.
        /// </summary>
        /// <param name="CSR">The certificate signing request, as PEM.</param>
        private String Signed(String CSR)
        {

            using var certificate = CertificateRequest.LoadSigningRequestPem(CSR, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions).
                                        Create(TestCA.SubjectName,
                                               X509SignatureGenerator.CreateForECDsa(testCAKey!),
                                               DateTimeOffset.UtcNow.AddDays(-1),
                                               DateTimeOffset.UtcNow.AddDays(30),
                                               Guid.NewGuid().ToByteArray());

            return certificate.ExportCertificatePem() + Environment.NewLine + TestCA.ExportCertificatePem();

        }

        /// <summary>
        /// The node that connects believes the test's CA: a TLS root of its own
        /// store, kept for what it judges the servers of its connections by.
        /// </summary>
        private void BelievesTheTestCA(WWCPNode Node)
        {

            Assert.That(Node.Certificates.Import(System.Text.Encoding.ASCII.GetBytes(TestCA.ExportCertificatePem()),
                                                 CertificateKind.TLSRoot,
                                                 null,
                                                 "The CA of the test",
                                                 [ Node.ConnectionsCertificateUsage ],
                                                 out _,
                                                 out var error),
                        Is.True, error);

        }

        /// <summary>
        /// The CSMS lets in the client certificates of the test's CA - once.
        /// </summary>
        private void TheCSMSAcceptsTheTestCA()
        {

            if (theCSMSAcceptsTheTestCA)
                return;

            Assert.That(CSMS.ClientTrust.TryAdd(TestCA.ExportCertificatePem(), "The CA of the test", out _, out _, out var error),
                        Is.True, error);

            theCSMSAcceptsTheTestCA = true;

        }

        /// <summary>
        /// What the node that connects signs in with: a key of its own, and a
        /// certificate of the test's CA for it whose common name is its login -
        /// that name is who the CSMS takes it for. It believes the test's CA,
        /// and the CSMS lets in what the test's CA vouches for.
        /// </summary>
        /// <param name="Client">The node that connects.</param>
        /// <param name="Login">The login it comes under.</param>
        /// <returns>The TLS identity of the node's certificate store, to name as its connection's.</returns>
        private String AClientCertificate(WWCPNode  Client,
                                          User_Id   Login)
        {

            String? error;

            BelievesTheTestCA(Client);
            TheCSMSAcceptsTheTestCA();

            // A node that makes no key for who it is is given one, as its
            // operator would give it one: a key, and a certificate of the
            // test's CA for it, imported together.
            if (!Client.Certificates.RequestKinds.Contains(CertificateKind.TLSIdentity))
            {

                using var key          = ECDsa.Create(ECCurve.NamedCurves.nistP256);

                var request            = new CertificateRequest($"CN={Login}", key, HashAlgorithmName.SHA256);

                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.2") ], false));   // TLS client

                using var certificate  = X509Certificate2.CreateFromPem(Signed(request.CreateSigningRequestPem()));
                using var withKey      = certificate.CopyWithPrivateKey(key);

                Assert.That(Client.Certificates.Import(new X509Certificate2Collection { withKey, TestCA }.Export(X509ContentType.Pkcs12)!,
                                                       CertificateKind.TLSIdentity,
                                                       null,
                                                       Login.ToString(),
                                                       out var imported,
                                                       out error),
                            Is.True, error);

                return imported!.Id;

            }

            Assert.That(Client.Certificates.TryCreateRequest(CertificateKind.TLSIdentity, Login.ToString(), null, null, null, null,
                                                             out var signingRequest, out error, out _),
                        Is.True, error);

            Assert.That(Client.Certificates.TryAnswerRequest(Signed(signingRequest!.CSR),
                                                             out var identity, out _, out _, out error, out _),
                        Is.True, error);

            Assert.That(identity, Is.Not.Null, "The signed certificate could not be put together with its key.");

            return identity!.Id;

        }

        #endregion

        #region StationPortSignIn / BeforeTheCSMSIsBuilt(Directory) / AfterEverythingStopped()

        /// <summary>
        /// Client certificates, and nothing else: security profile 3.
        /// </summary>
        protected override String StationPortSignIn
            => "tlsClientCertificate";

        /// <summary>
        /// A key of the CSMS's own and a certificate of the test's CA for it,
        /// for 127.0.0.1, in the store beside its configuration file before it
        /// is built: this is what makes its station port speak TLS.
        /// </summary>
        protected override Task BeforeTheCSMSIsBuilt(String Directory)
        {

            var store = new CertificateStore(
                            Path.Combine(Directory, CertificatesConfiguration.DefaultDirectory),
                            new cloud.charging.open.protocols.WWCP.Node.Logging.EventLog(),
                            NodeName:      "CSMS",
                            Listeners:     [ OCPPServingNode.StationListener ],
                            RequestKinds:  [ CertificateKind.TLSServerIdentity ]
                        );

            store.Reload();

            Assert.That(store.TryCreateRequest(CertificateKind.TLSServerIdentity,
                                               "CN=127.0.0.1",
                                               null,
                                               new CertificateRequestAsks(ReachableAs: [ "127.0.0.1" ]),
                                               [ OCPPServingNode.StationListener ],
                                               null,
                                               out var request,
                                               out var error,
                                               out _),
                        Is.True, error);

            Assert.That(store.TryAnswerRequest(Signed(request!.CSR), out _, out _, out _, out error, out _),
                        Is.True, error);

            return Task.CompletedTask;

        }

        /// <summary>
        /// The nodes have stopped: the test's CA, which Windows' TLS put into
        /// the intermediate CA store, comes out of it again.
        /// </summary>
        protected override void AfterEverythingStopped()
        {

            InstalledAuthorities.Remove(testCA);

            testCA?.   Dispose();
            testCAKey?.Dispose();

            testCA                   = null;
            testCAKey                = null;
            theCSMSAcceptsTheTestCA  = false;

        }

        #endregion

        #region TheStationsWayIn(NewStation, Login)

        /// <summary>
        /// A WebSocket of the station port over TLS, and the station's
        /// certificate, which names it: the URL names nobody.
        /// </summary>
        protected override WayIn TheStationsWayIn(Station  NewStation,
                                                  User_Id  Login)

            => new (URL.Parse($"wss://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value}"),
                    Certificate: AClientCertificate(NewStation, Login));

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
        /// A WebSocket of the station port over TLS that ends with the EMSP's
        /// login, and the EMSP's certificate, which names it as well.
        /// </summary>
        protected override WayIn TheEMSPsWayIn(User_Id Login)

            => new (URL.Parse($"wss://127.0.0.1:{CSMS.OCPPServerSettings.TCPPort!.Value}/{Login}"),
                    Certificate: AClientCertificate(TheEMSP, Login));

        #endregion


        #region BothSignIn_WithTheirCertificates_OverTLS()

        /// <summary>
        /// The station port of the CSMS speaks TLS, and the station and the
        /// EMSP are connected to it with their certificates and no password:
        /// the CSMS knows the certificate the station signed in with.
        /// </summary>
        [Test]
        public void BothSignIn_WithTheirCertificates_OverTLS()
        {

            var stationConnection  = TheStation.Connections.Connections.First(connection => connection.Id == TheStationsConnection);
            var emspConnection     = TheEMSP.   Connections.Connections.First(connection => connection.Id == TheEMSPsConnection);
            var noted              = CSMS.StationCertificates.Get(StationLogin.ToString(), "ChargingStationCertificate");

            Assert.Multiple(() => {

                Assert.That(CSMS.OCPPServerTLS,   Is.True,                  "The station port of the CSMS does not speak TLS.");
                Assert.That(CSMS.OCPPServerURL,   Does.StartWith("wss://"));

                Assert.That(stationConnection.CertificateId,     Is.Not.Null,  "The station does not show a certificate.");
                Assert.That(stationConnection.AuthenticationId,  Is.Null,      "The station signs in with credentials beside its certificate.");
                Assert.That(emspConnection.   CertificateId,     Is.Not.Null,  "The EMSP does not show a certificate.");
                Assert.That(emspConnection.   AuthenticationId,  Is.Null,      "The EMSP signs in with credentials beside its certificate.");

                Assert.That(noted?.Source,        Is.EqualTo("presented"),  $"The CSMS does not know the certificate the station signed in with.{Story()}");

            });

        }

        #endregion

    }

}
