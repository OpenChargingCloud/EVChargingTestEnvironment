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

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.SSH;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using WWCPNode  = cloud.charging.open.protocols.WWCP.Node.WWCPNode;
using Station   = cloud.charging.open.ChargingStation.ChargingStation;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// ACS_2_CSMS_2_EMSP over CBOR and SSH: the station connects to the SSH
    /// server of the CSMS and speaks OCPP 2.1 in CBOR ("ocpp2.1cbor"); the EMSP
    /// connects to the same SSH server, which serves OCPI beside OCPP, under the
    /// login "DE-GDF", and speaks OCPI 2.3.0 in CBOR ("ocpi2.3.0cbor").
    /// </summary>
    /// <remarks>
    /// The keys are the test's, handed out before anything is built: the host
    /// key of the CSMS, put where the CSMS keeps it, and the keys the station
    /// and the EMSP sign in with, put where each keeps its own. Nobody makes a
    /// key of its own; the CSMS knows the station and the EMSP by the public
    /// halves of theirs, and both pin the host key of the CSMS before they
    /// ever saw it.
    /// </remarks>
    [TestFixture]
    public class CS_2_CSMS_2_EMSP_CBOR_SSH : ACS_2_CSMS_2_EMSP_CBOR
    {

        #region Data

        private ISshHostKey?  csmsHostKey;
        private ISshHostKey?  stationKey;
        private ISshHostKey?  emspKey;

        #endregion

        #region OneTimeSetUp

        /// <summary>
        /// The keys of this test: the host key of the CSMS, and the keys of the
        /// station and of the EMSP.
        /// </summary>
        [OneTimeSetUp]
        public void TheKeys()
        {
            csmsHostKey  = SshHostKey.GenerateEd25519();
            stationKey   = SshHostKey.GenerateEd25519();
            emspKey      = SshHostKey.GenerateEd25519();
        }

        private ISshHostKey CSMSHostKey
            => csmsHostKey ?? throw new InvalidOperationException("The test has no host key for the CSMS.");

        private ISshHostKey StationKey
            => stationKey  ?? throw new InvalidOperationException("The test has no key for the station.");

        private ISshHostKey EMSPKey
            => emspKey     ?? throw new InvalidOperationException("The test has no key for the EMSP.");

        /// <summary>
        /// The host key of the CSMS, as a client pins it: "SHA256:...".
        /// </summary>
        private String CSMSHostKeyFingerprint
            => SshFingerprint.Sha256(CSMSHostKey.PublicKeyBlob);

        #endregion

        #region The keys, handed out

        /// <summary>
        /// The CSMS has an SSH server, which takes OCPP and OCPI.
        /// </summary>
        protected override Boolean CSMSServesSSH
            => true;

        /// <summary>
        /// The host key of the CSMS, where the CSMS keeps it: beside its
        /// configuration file.
        /// </summary>
        protected override Task BeforeTheCSMSIsBuilt(String Directory)

            => Hand(CSMSHostKey, Path.Combine(Directory, WWCPNode.DefaultSSHDirectory, WWCPNode.SSHHostKeyFileName), "csms@tests");

        /// <summary>
        /// The key the EMSP signs in with, where it keeps its own.
        /// </summary>
        protected override Task BeforeTheEMSPIsBuilt(String Directory)

            => Hand(EMSPKey,    ClientKeyPathIn(Directory), "emsp@tests");

        /// <summary>
        /// The key the station signs in with, where it keeps its own.
        /// </summary>
        protected override Task BeforeTheStationIsBuilt(String Directory)

            => Hand(StationKey, ClientKeyPathIn(Directory), "cs001@tests");

        /// <summary>
        /// Where a node whose configuration file is in the directory keeps the
        /// key it signs in to SSH servers with.
        /// </summary>
        private static String ClientKeyPathIn(String Directory)

            => Path.Combine(Directory, ConnectionStore.DefaultDirectoryName, SshClientKey.DirectoryName, SshClientKey.FileName);

        private static Task Hand(ISshHostKey  Key,
                                 String       PrivateKeyPath,
                                 String       Comment)
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(PrivateKeyPath)!);
            return SshKeyGenerator.WriteKeyPairAsync(Key, PrivateKeyPath, Comment);
        }

        #endregion

        #region TheStationsWayIn(NewStation, Login)

        /// <summary>
        /// The SSH server of the CSMS, which knows the station by the public half
        /// of the key it was handed, and whose host key the station pins.
        /// </summary>
        protected override (URL URL, String? Credentials, String? SshHostKey) TheStationsWayIn(Station  NewStation,
                                                                                             User_Id  Login)
        {

            Assert.That(CSMS.TryAddStationSSHKey(Login, SshPublicKey.FromHostKey(StationKey).ToAuthorizedKeyLine(), "test", null, I18NString.Create("The station"), "tests", out _, out var error, out _),
                        Is.True, error);

            return (URL.Parse($"ssh://{Login}@127.0.0.1:{CSMS.SSHPort!.Value.ToUInt16()}"), null, CSMSHostKeyFingerprint);

        }

        #endregion

        #region TheEMSPsWayIn(Login)

        /// <summary>
        /// The SSH server of the CSMS, which knows the EMSP by the public half of
        /// the key it was handed, and whose host key the EMSP pins.
        /// </summary>
        protected override (URL URL, String? Credentials, String? SshHostKey) TheEMSPsWayIn(User_Id Login)
        {

            Assert.That(CSMS.TryAddStationSSHKey(Login, SshPublicKey.FromHostKey(EMSPKey).ToAuthorizedKeyLine(), "test", null, I18NString.Create("The EMSP"), "tests", out _, out var error, out _),
                        Is.True, error);

            return (URL.Parse($"ssh://{Login}@127.0.0.1:{CSMS.SSHPort!.Value.ToUInt16()}"), null, CSMSHostKeyFingerprint);

        }

        #endregion

        #region ListenToTheCSMS()

        /// <summary>
        /// The SSH server of the CSMS: its OCPP, and beside it, OCPI per version.
        /// </summary>
        protected override void ListenToTheCSMS()
        {

            foreach (var server in new[] { (WWCPSshServer) CSMS.StationSSHServer! }.Concat(CSMS.OCPIServer!.SshServers))
            {

                server.OnCBORMessageReceived += (timestamp, transport, connection, messageTimestamp, eventTrackingId, sourceNodeId, message, cancellationToken) => {
                    Heard(true,  connection.Subprotocol);
                    return Task.CompletedTask;
                };

                server.OnJSONMessageReceived += (timestamp, transport, connection, messageTimestamp, eventTrackingId, sourceNodeId, message, cancellationToken) => {
                    Heard(false, connection.Subprotocol);
                    return Task.CompletedTask;
                };

            }

        }

        #endregion


        #region TheKeysTheTestHandedOut_AreTheKeysOfTheNodes()

        /// <summary>
        /// The CSMS shows the host key it was handed, and made none; the station
        /// and the EMSP sign in with the keys they were handed, and made none.
        /// </summary>
        [Test]
        public void TheKeysTheTestHandedOut_AreTheKeysOfTheNodes()
        {

            Assert.Multiple(() => {

                Assert.That(CSMS.SSHHostKey,          Is.EqualTo($"{CSMSHostKey.AlgorithmNames[0]} {CSMSHostKeyFingerprint}"), "The CSMS does not show the host key it was handed.");
                Assert.That(TheStation.SshKey.Fingerprint,  Is.EqualTo(SshFingerprint.Sha256(StationKey.PublicKeyBlob)),  "The station does not sign in with the key it was handed.");
                Assert.That(TheEMSP.   SshKey.Fingerprint,  Is.EqualTo(SshFingerprint.Sha256(EMSPKey.   PublicKeyBlob)),  "The EMSP does not sign in with the key it was handed.");

                Assert.That(CSMS.Log.Recent(200).Select(entry => entry.Message), Has.None.Contains("A host key was made"), "The CSMS made a host key of its own.");

            });

        }

        #endregion

    }

}
