/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using cloud.charging.open.protocols.OCPI;
using cloud.charging.open.protocols.WWCP.Node.Connections;

using V           = cloud.charging.open.protocols.OCPIv2_3_0;
using CSMSv2_3_0  = cloud.charging.open.CSMS.OCPI.OCPIv2_3_0;
using EMSPv2_3_0  = cloud.charging.open.EMSP.OCPI.OCPIv2_3_0;
using EVSEPlace   = cloud.charging.open.EMSP.OCPI.EVSEPlace;

#endregion

namespace cloud.charging.open.TestEnvironment.Tests.EndToEnd
{

    /// <summary>
    /// What the CSMS and the EMSP send each other on their own over their line of
    /// OCPI, with no way over HTTP between them.
    /// </summary>
    public abstract partial class ACS_2_CSMS_2_EMSP
    {

        #region Data

        private const String  KeptCard      = "04E5E5E5E5E5E5";
        private const String  TakenCard     = "04F6F6F6F6F6F6";
        private const String  LateCard      = "04070707070707";

        private CSMSv2_3_0  AtTheOperator
            => CSMS.   OCPIVersions.OfType<CSMSv2_3_0>().Single();

        private EMSPv2_3_0  AtTheEMSPSide
            => TheEMSP.OCPIVersions.OfType<EMSPv2_3_0>().Single();

        #endregion

        #region (private) PartnersByName() / ACPOByName(PartyId) / SaidOverHTTP()

        /// <summary>
        /// The category of the tests in which the two have no way over HTTP.
        /// </summary>
        private const String  LineAlone  = "OCPI over the line alone";

        private static Boolean IsLineAlone
            => TestContext.CurrentContext.Test.Properties["Category"].Contains(LineAlone);

        /// <summary>
        /// The two are partners by name alone: neither has a token or a versions
        /// URL of the other, and what goes between them goes over the line.
        /// </summary>
        private async Task PartnersByName()
        {

            await ACPOByName(CSMS.PartyId.PartyId.ToString());

            var added = await CSMS.AddRemotePartyAsync(new JObject(
                                  new JProperty("version",      OCPIVersion),
                                  new JProperty("countryCode",  TheEMSP.PartyId.CountryCode.ToString()),
                                  new JProperty("partyId",      TheEMSP.PartyId.PartyId.    ToString()),
                                  new JProperty("role",         "EMSP"),
                                  new JProperty("name",         "An EMSP without HTTP")
                              ));

            Assert.That(added.Success, Is.True, added.Message);

        }

        private async Task ACPOByName(String PartyId)
        {

            var added = await TheEMSP.AddRemotePartyAsync(new JObject(
                                  new JProperty("version",      OCPIVersion),
                                  new JProperty("countryCode",  "DE"),
                                  new JProperty("partyId",      PartyId),
                                  new JProperty("role",         "CPO"),
                                  new JProperty("name",         "A CPO without HTTP")
                              ));

            Assert.That(added.Success, Is.True, added.Message);

        }

        private Int32 SaidOverHTTP()

            => CSMS.   Log.Recent(500).Count(entry => entry.Message.Contains(" over HTTP on OCPI")) +
               TheEMSP.Log.Recent(500).Count(entry => entry.Message.Contains(" over HTTP on OCPI"));

        #endregion

        #region (private) TheTransports

        /// <summary>
        /// Which way both speak OCPI, where the test says so: what their "ocpi"
        /// sections say besides.
        /// </summary>
        private static JObject TheTransports
        {
            get
            {

                var said  = TestContext.CurrentContext.Test.Properties;
                var json  = new JObject();

                if (said.Get("transport")        is String all)
                    json.Add("transport", all);

                if (said.Get("partnerTransport") is String one)
                    json.Add("partnerTransports", new JObject(new JProperty("DE-GDF", one), new JProperty("DE*GEF", one)));

                return json;

            }
        }

        #endregion

        #region (private) TheLineGoes() / TheLineIsBack()

        /// <summary>
        /// The EMSP lets go of its connection to the CSMS.
        /// </summary>
        private async Task TheLineGoes()
        {

            Assert.That(TheEMSP.Connections.TryRemoveConnection(TheEMSPsConnection, out var error), Is.True, error);

            await Until(() => CSMS.OCPILineTo(TheEMSP.PartyId, OCPIVersion) is null, "The line between the EMSP and the CSMS going down");

        }

        /// <summary>
        /// The EMSP connects to the CSMS again, as before.
        /// </summary>
        private async Task TheLineIsBack(ConnectionEntry Before)
        {

            Assert.That(TheEMSP.Connections.TryAddConnection(Before.Description,
                                                             Before.URL,
                                                             "CPO",
                                                             true,
                                                             Before.AuthenticationId,
                                                             Before.CertificateId,
                                                             out emspConnection,
                                                             out var error,
                                                             SshHostKey:    Before.SshHostKey,
                                                             Encoding:      Encoding,
                                                             OCPIVersion:   OCPIVersion),
                        Is.True, error);

            await Until(() => CSMS.OCPILineTo(TheEMSP.PartyId, OCPIVersion) is not null, "The EMSP connecting to the CSMS again");

        }

        #endregion

        #region (private) Objects of the operator

        private static DateTimeOffset Now
            => DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        private V.Tariff ATariff(String Id, Decimal Price)

            => new (CSMS.PartyId.CountryCode,
                    CSMS.PartyId.PartyId,
                    Tariff_Id.Parse(Id),
                    Currency.EUR,
                    [ new V.TariffElement(new V.PriceComponent(TariffDimension.ENERGY, Price, 19m)) ],
                    V.TaxIncluded.Yes,
                    TariffType.REGULAR,
                    LastUpdated: Now);

        private V.Session ASession(String Id, String EMSPId)
        {

            var json = JObject.Parse($$"""
                       {
                         "country_code": "{{CSMS.PartyId.CountryCode}}", "party_id": "{{CSMS.PartyId.PartyId}}", "id": "{{Id}}",
                         "start_date_time": "{{Now.ToISO8601()}}", "kwh": 1.5,
                         "cdr_token": { "country_code": "DE", "party_id": "{{EMSPId}}", "uid": "{{KeptCard}}", "type": "RFID", "contract_id": "DE-GDF-C12345678-X" },
                         "auth_method": "WHITELIST", "location_id": "{{TheLocation}}", "evse_uid": "E1", "connector_id": "1",
                         "currency": "EUR", "status": "ACTIVE", "last_updated": "{{Now.ToISO8601()}}"
                       }
                       """);

            Assert.That(V.Session.TryParse(json, out var session, out var error), Is.True, error);

            return session!;

        }

        private JObject ACDR(String Id)

            => JObject.Parse($$"""
               {
                 "country_code": "{{CSMS.PartyId.CountryCode}}", "party_id": "{{CSMS.PartyId.PartyId}}", "id": "{{Id}}",
                 "start_date_time": "{{(Now - TimeSpan.FromHours(1)).ToISO8601()}}", "end_date_time": "{{Now.ToISO8601()}}", "session_id": "S1",
                 "cdr_token": { "country_code": "DE", "party_id": "GDF", "uid": "{{KeptCard}}", "type": "RFID", "contract_id": "DE-GDF-C12345678-X" },
                 "auth_method": "WHITELIST",
                 "cdr_location": { "id": "{{TheLocation}}", "address": "Ladestraße 1", "city": "Jena", "postal_code": "07743", "country": "DEU",
                                   "coordinates": { "latitude": "50.9", "longitude": "11.6" }, "evse_uid": "E1", "evse_id": "DE*GEF*E1*1", "connector_id": "1",
                                   "connector_standard": "IEC_62196_T2_COMBO", "connector_format": "CABLE", "connector_power_type": "DC" },
                 "currency": "EUR",
                 "charging_periods": [ { "start_date_time": "{{(Now - TimeSpan.FromHours(1)).ToISO8601()}}", "dimensions": [ { "type": "ENERGY", "volume": 20 } ] } ],
                 "total_cost": { "before_taxes": 9.8, "taxes": [ { "name": "VAT", "percentage": 19, "amount": 1.86 } ] },
                 "total_energy": 20, "total_time": 1, "last_updated": "{{Now.ToISO8601()}}"
               }
               """);

        private EVSEPlace APlaceAt(RemoteParty_Id CPO)
            => new (AtTheEMSPSide, CPO, TheLocation, "E1", "DE*GEF*E1*1");

        private Boolean TheEMSPHas(IEnumerable<JObject> Objects, String Id)
            => Objects.Any(json => json.Value<String>("id") == Id);

        private Boolean? ValidAtTheCSMS(String UID)
            => CSMS.OCPIVersions.SelectMany(version => version.Tokens).
                                 FirstOrDefault(token => token.Value<String>("uid") == UID)?.
                                 Value<Boolean>("valid");

        #endregion


        #region WhatIsNew_IsSentOverTheLineAlone()

        /// <summary>
        /// With no way over HTTP, what is new at one end reaches the other over the
        /// line: a card of the EMSP, and that it is valid no more; a tariff of the
        /// operator, its new price, and that it is no more; the sessions of the
        /// EMSP's tokens and no other's; and a charge detail record.
        /// </summary>
        [Test]
        [Category(LineAlone)]
        public async Task WhatIsNew_IsSentOverTheLineAlone()
        {

            var common =  AtTheOperator.CommonAPI;

            // A card, and that it is valid no more.
            await TheEMSPIssues(TakenCard, "ALLOWED");
            Assert.That((await TheEMSP.RemoveTokenAsync(OCPIVersion, TakenCard)).Success, Is.True);
            await Until(() => ValidAtTheCSMS(TakenCard) == false, "The CSMS learning that a card taken away is valid no more");

            // A tariff, its new price, and its end.
            Assert.That((await common.AddTariff(ATariff("AC1", 0.49m))).IsSuccess, Is.True);
            await Until(() => TheEMSPHas(AtTheEMSPSide.Tariffs, "AC1"), "The tariff reaching the EMSP");

            Assert.That((await common.AddOrUpdateTariff(ATariff("AC1", 0.39m))).IsSuccess, Is.True);
            await Until(() => AtTheEMSPSide.Tariffs.Any(tariff => tariff.ToString().Contains("0.39")), "The new price reaching the EMSP");

            Assert.That((await common.RemoveTariff(CSMS.PartyId, Tariff_Id.Parse("AC1"))).IsSuccess, Is.True);
            await Until(() => !TheEMSPHas(AtTheEMSPSide.Tariffs, "AC1"), "The EMSP learning that the tariff is no more");

            // The sessions of its tokens, and of no other's.
            Assert.That((await common.AddSession(ASession("OTHERS", "ABC"))).IsSuccess, Is.True);
            Assert.That((await common.AddSession(ASession("OURS",   "GDF"))).IsSuccess, Is.True);
            await Until(() => TheEMSPHas(AtTheEMSPSide.Sessions, "OURS"), "The session reaching the EMSP");

            // A charge detail record, and once more, as after an answer that was lost.
            var cdr = ACDR("CDR1");
            Assert.That(await AtTheOperator.SendCDR(cdr, "DE*GDF"), Is.Null, Story());
            Assert.That(await AtTheOperator.SendCDR(cdr, "DE*GDF"), Is.Null, Story());

            Assert.Multiple(() => {
                Assert.That(AtTheEMSPSide.CDRs.Count(json => json.Value<String>("id") == "CDR1"), Is.EqualTo(1),        "The EMSP does not have the charge detail record once.");
                Assert.That(TheEMSPHas(AtTheEMSPSide.Sessions, "OTHERS"),                         Is.False,            "The EMSP was told of a session of another EMSP.");
                Assert.That(SaidOverHTTP(),                                                       Is.Zero, $"Something was sent over HTTP.{Story()}");
                Assert.That(CSMS.Log.Recent(300).Select(entry => entry.Message),
                            Has.Some.Contains($"The tariff 'AC1' was sent to ").And.Contains($" over {OCPISubprotocol} on OCPI {OCPIVersion}."), Story());
            });

        }

        #endregion

        #region WhatChangedWithoutALine_IsSentOnceItIsBack()

        /// <summary>
        /// What changed while there was no line and no HTTP reaches the far end
        /// once the line is back: a new card, a card taken away, a new location, a
        /// new tariff and one that is no more, a session - and a charge detail
        /// record is refused until then, to be sent again.
        /// </summary>
        [Test]
        [Category(LineAlone)]
        public async Task WhatChangedWithoutALine_IsSentOnceItIsBack()
        {

            var common =  AtTheOperator.CommonAPI;

            await TheEMSPIssues(TakenCard, "ALLOWED");
            Assert.That((await common.AddTariff(ATariff("OLD", 0.49m))).IsSuccess, Is.True);
            await Until(() => TheEMSPHas(AtTheEMSPSide.Tariffs, "OLD"), "The tariff reaching the EMSP");

            var connection = TheEMSP.Connections.Connections.First(connection => connection.Id == TheEMSPsConnection);

            await TheLineGoes();

            Assert.That((await TheEMSP.RemoveTokenAsync(OCPIVersion, TakenCard)).Success, Is.True);
            Assert.That((await TheEMSP.AddTokenAsync(new JObject(new JProperty("version", OCPIVersion), new JProperty("uid", LateCard)))).Success, Is.True);
            Assert.That((await common.RemoveTariff(CSMS.PartyId, Tariff_Id.Parse("OLD"))).IsSuccess, Is.True);
            Assert.That((await common.AddTariff (ATariff("NEW", 0.59m))).           IsSuccess, Is.True);
            Assert.That((await common.AddSession(ASession("LATE", "GDF"))).         IsSuccess, Is.True);
            Assert.That((await CSMS.AddLocationAsync(new JObject(
                                                         new JProperty("version",     OCPIVersion),
                                                         new JProperty("id",          "LOC2"),
                                                         new JProperty("name",        "Am Ladepark 2"),
                                                         new JProperty("postalCode",  "07743"),
                                                         new JProperty("address",     "Ladestraße 2"),
                                                         new JProperty("city",        "Jena"),
                                                         new JProperty("country",     "DEU"),
                                                         new JProperty("latitude",    50.9),
                                                         new JProperty("longitude",   11.6),
                                                         new JProperty("timeZone",    "Europe/Berlin")
                                                     ))).Success, Is.True);

            Assert.That(await AtTheOperator.SendCDR(ACDR("CDR2"), "DE*GDF"), Does.Contain("no way to reach"));

            Assert.Multiple(() => {
                Assert.That(ValidAtTheCSMS(TakenCard),                    Is.True,  "The CSMS was told of the card without a line.");
                Assert.That(TheEMSPHas(AtTheEMSPSide.Tariffs, "OLD"),     Is.True,  "The EMSP was told of the tariff without a line.");
            });

            await TheLineIsBack(connection);

            await Until(() => ValidAtTheCSMS(TakenCard) == false,                "The CSMS learning that a card taken away is valid no more");
            await Until(() => ValidAtTheCSMS(LateCard)  == true,                 "The new card reaching the CSMS");
            await Until(() => !TheEMSPHas(AtTheEMSPSide.Tariffs,   "OLD"),       "The EMSP learning that the tariff is no more");
            await Until(() =>  TheEMSPHas(AtTheEMSPSide.Tariffs,   "NEW"),       "The new tariff reaching the EMSP");
            await Until(() =>  TheEMSPHas(AtTheEMSPSide.Locations, "LOC2"),      "The new location reaching the EMSP");
            await Until(() =>  TheEMSPHas(AtTheEMSPSide.Sessions,  "LATE"),      "The session reaching the EMSP");

            Assert.That(await AtTheOperator.SendCDR(ACDR("CDR2"), "DE*GDF"), Is.Null,              Story());
            Assert.That(SaidOverHTTP(),                                      Is.Zero, $"Something was sent over HTTP.{Story()}");

        }

        #endregion

        #region WhatWasRefused_IsSentAgain_OnceTheOperatorIsAPartner()

        /// <summary>
        /// The EMSP takes nothing of a CPO that is no partner of its: a tariff is
        /// refused, and sent again by itself once the operator is one - over the
        /// line that was up all the time.
        /// </summary>
        [Test]
        [Category(LineAlone)]
        public async Task WhatWasRefused_IsSentAgain_OnceTheOperatorIsAPartner()
        {

            Assert.That((await AtTheEMSPSide.RemoveRemoteParty(AtTheEMSPSide.RemoteParties.Single().Id)).Success, Is.True);
            Assert.That((await AtTheOperator.CommonAPI.AddTariff(ATariff("AC2", 0.49m))).IsSuccess,               Is.True);

            await Until(() => CSMS.Log.Recent(300).Any(entry => entry.Message.Contains("The tariff 'AC2' was not taken by ") && entry.Message.Contains("SecurityError")),
                        "The EMSP refusing the tariff of a CPO it does not know");

            Assert.That(TheEMSPHas(AtTheEMSPSide.Tariffs, "AC2"), Is.False);

            await ACPOByName(CSMS.PartyId.PartyId.ToString());

            await Until(() => TheEMSPHas(AtTheEMSPSide.Tariffs, "AC2"), "The tariff being sent again, and taken");

        }

        #endregion

        #region AStartAndAStop_GoOverTheLine_WithTheTicket()

        /// <summary>
        /// The EMSP's START_SESSION and STOP_SESSION go over its line, with what
        /// goes beside them - the charging ticket and the request of its holder -,
        /// and what came of them comes back.
        /// </summary>
        [Test]
        [Category(LineAlone)]
        public async Task AStartAndAStop_GoOverTheLine_WithTheTicket()
        {

            var arrived    = new ConcurrentDictionary<String, JObject>();
            var messaging  = CSMS.OCPINetworkingNode.Messaging;
            var gate       = messaging.RequestGate;

            messaging.RequestGate = (line, action, payload) => {
                arrived[action] = (JObject) payload.DeepClone();
                return gate?.Invoke(line, action, payload);
            };

            AtTheOperator.CPOAPI.OnStartSessionCommand += (asker, from, to, command) => Task.FromResult(new V.CommandResult(V.CommandResultTypes.ACCEPTED));
            AtTheOperator.CPOAPI.OnStopSessionCommand  += (asker, from, to, command) => Task.FromResult(new V.CommandResult(V.CommandResultTypes.ACCEPTED));

            var operator_  = AtTheEMSPSide.RemoteParties.Single().Id;
            var start      = Guid.NewGuid().ToString("N");
            var stop       = Guid.NewGuid().ToString("N");

            var started    = await AtTheEMSPSide.StartSession(APlaceAt(operator_), Token_Id.Parse("T-0123456789ABCDEF"), "REF1", start,
                                                              new JObject(new JProperty("charging_ticket", "dGlja2V0"), new JProperty("start_request", "c3RhcnQ=")));

            Assert.That(started.Accepted, Is.True, $"{started.Message}{Story()}");

            Assert.That((await AtTheOperator.CommonAPI.AddSession(ASession("RUNNING", "GDF"))).IsSuccess, Is.True);

            var stopped    = await AtTheEMSPSide.StopSession(operator_, "RUNNING", stop,
                                                             new JObject(new JProperty("charging_ticket", "dGlja2V0"), new JProperty("stop_request", "c3RvcA==")));

            Assert.That(stopped.Accepted, Is.True, $"{stopped.Message}{Story()}");

            await Until(() => AtTheEMSPSide.TryGetCommandResult(start, out _), "What came of the start reaching the EMSP");
            await Until(() => AtTheEMSPSide.TryGetCommandResult(stop,  out _), "What came of the stop reaching the EMSP");

            Assert.Multiple(() => {
                Assert.That(started.Message,                                              Does.Contain($"over {OCPISubprotocol}"));
                Assert.That(stopped.Message,                                              Does.Contain($"over {OCPISubprotocol}"));
                Assert.That(arrived["StartSession"].Value<String>("charging_ticket"),     Is.EqualTo("dGlja2V0"),  "The start came without the ticket.");
                Assert.That(arrived["StartSession"].Value<String>("start_request"),       Is.EqualTo("c3RhcnQ="));
                Assert.That(arrived["StartSession"].Value<String>("id"),                  Is.EqualTo(start));
                Assert.That(arrived["StopSession"]. Value<String>("charging_ticket"),     Is.EqualTo("dGlja2V0"),  "The stop came without the ticket.");
                Assert.That(arrived["StopSession"]. Value<String>("stop_request"),        Is.EqualTo("c3RvcA=="));
            });

        }

        #endregion

        #region ACommandForAnotherCPO_IsNotSentOverThisLine()

        /// <summary>
        /// The EMSP has two CPOs, and one line that names neither: a start at the
        /// other one is not sent over it.
        /// </summary>
        [Test]
        [Category(LineAlone)]
        public async Task ACommandForAnotherCPO_IsNotSentOverThisLine()
        {

            await ACPOByName("ABC");

            var arrived    = new ConcurrentQueue<String>();
            var messaging  = CSMS.OCPINetworkingNode.Messaging;
            var gate       = messaging.RequestGate;

            messaging.RequestGate = (line, action, payload) => {
                arrived.Enqueue(action);
                return gate?.Invoke(line, action, payload);
            };

            var another  = AtTheEMSPSide.RemoteParties.Single(party => party.PartyId.ToString() == "ABC").Id;
            var answer   = await AtTheEMSPSide.StartSession(APlaceAt(another), Token_Id.Parse("T-0123456789ABCDEF"), "REF2", Guid.NewGuid().ToString("N"), []);

            Assert.Multiple(() => {
                Assert.That(answer.Accepted, Is.False);
                Assert.That(answer.Message,  Does.Contain("There is no way to"));
                Assert.That(arrived,         Does.Not.Contain("StartSession"));
            });

        }

        #endregion

        #region SetToHTTPS_NothingIsSentOverTheLine()

        /// <summary>
        /// Both are set to HTTPS with a token for each other: a card, a tariff, a
        /// session, a charge detail record, a real-time authorization and a start
        /// go so, though there is a line between them that could take them.
        /// </summary>
        [Test]
        [Property("partnerTransport", "https")]
        public async Task SetToHTTPS_NothingIsSentOverTheLine()
        {

            await TheEMSPIssues(AskedCard, "NEVER");

            Assert.That((await AtTheOperator.CommonAPI.AddTariff (ATariff ("AC3", 0.49m))).  IsSuccess, Is.True);
            Assert.That((await AtTheOperator.CommonAPI.AddSession(ASession("OURS", "GDF"))).IsSuccess, Is.True);

            await Until(() => TheEMSPHas(AtTheEMSPSide.Tariffs,  "AC3"),  "The tariff reaching the EMSP");
            await Until(() => TheEMSPHas(AtTheEMSPSide.Sessions, "OURS"), "The session reaching the EMSP");

            Assert.That(await AtTheOperator.SendCDR(ACDR("CDR3"), "DE*GDF"), Is.Null, Story());

            var (charging, _, error)  = await TheStation.StartLocally(null, AskedCard);

            Assert.That(charging, Is.Not.Null, $"The card its EMSP allows did not start a session: {error}{Story()}");

            var start                 = await AtTheEMSPSide.StartSession(APlaceAt(AtTheEMSPSide.RemoteParties.Single().Id), Token_Id.Parse("T-0123456789ABCDEF"), "REF3", Guid.NewGuid().ToString("N"), []);

            Assert.Multiple(() => {

                Assert.That(TheEMSPHas(AtTheEMSPSide.CDRs, "CDR3"),   Is.True);
                Assert.That(AskedAtTheEMSP(AskedCard),                Is.EqualTo(1));
                Assert.That(AskedOverTheLine(AskedCard),              Is.False,       $"The EMSP was asked over the line.{Story()}");
                Assert.That(start.Message,                            Does.Not.Contain("over ocpi").And.Not.Contain("no way"), start.Message);

                Assert.That(CSMS.   Log.Recent(500).Concat(TheEMSP.Log.Recent(500)).Select(entry => entry.Message),
                            Has.None.Contains($" over {OCPISubprotocol} on OCPI"),    $"Something was sent over the line.{Story()}");

                Assert.That(cborAtTheCSMS.Concat(jsonAtTheCSMS),      Has.None.EqualTo(OCPISubprotocol), "A message of OCPI reached the CSMS over the line.");

            });

        }

        #endregion

        #region SetToWebSocketOrSSH_NothingIsSentOverHTTPS()

        /// <summary>
        /// Both are set to a WebSocket or SSH alone. The operator has a token and
        /// the versions URL of the EMSP, and does not use them: without the line
        /// nothing is sent, and once it is back everything is.
        /// </summary>
        [Test]
        [Property("transport", "websocketOrSSH")]
        public async Task SetToWebSocketOrSSH_NothingIsSentOverHTTPS()
        {

            var common      = AtTheOperator.CommonAPI;
            var connection  = TheEMSP.Connections.Connections.First(connection => connection.Id == TheEMSPsConnection);

            Assert.That(AtTheOperator.CPOAPI.GetEMSPClient(TheEMSP.PartyId), Is.Not.Null, "The operator could not call the EMSP over HTTPS anyway.");

            Assert.That((await common.AddTariff(ATariff("AC4", 0.49m))).IsSuccess, Is.True);
            await Until(() => TheEMSPHas(AtTheEMSPSide.Tariffs, "AC4"), "The tariff reaching the EMSP over the line");

            await TheLineGoes();

            Assert.That((await common.AddTariff(ATariff("AC5", 0.59m))).IsSuccess, Is.True);

            var refused     = await AtTheOperator.SendCDR(ACDR("CDR4"), "DE*GDF");
            var notStarted  = await AtTheEMSPSide.StartSession(APlaceAt(AtTheEMSPSide.RemoteParties.Single().Id), Token_Id.Parse("T-0123456789ABCDEF"), "REF4", Guid.NewGuid().ToString("N"), []);

            Assert.Multiple(() => {
                Assert.That(refused,                                    Does.Contain("over a WebSocket or SSH alone"));
                Assert.That(notStarted.Message,                         Does.Contain("over a WebSocket or SSH alone"));
                Assert.That(TheEMSPHas(AtTheEMSPSide.Tariffs, "AC5"),   Is.False);
            });

            await TheLineIsBack(connection);

            await Until(() => TheEMSPHas(AtTheEMSPSide.Tariffs, "AC5"), "The other tariff reaching the EMSP once the line is back");

            Assert.That(await AtTheOperator.SendCDR(ACDR("CDR4"), "DE*GDF"), Is.Null, Story());
            Assert.That(SaidOverHTTP(),                                      Is.Zero, $"Something was sent over HTTP.{Story()}");

        }

        #endregion

    }

}
