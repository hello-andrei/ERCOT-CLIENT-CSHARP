using System;
using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.ServiceModel;
using System.ServiceModel.Channels;
using System.ServiceModel.Description;
using System.ServiceModel.Dispatcher;
using System.ServiceModel.Security;
using System.ServiceModel.Security.Tokens;
using System.Text;
using System.Threading.Tasks;
using System.Xml;

namespace ErcotClient
{
    internal class Program
    {
        private const string CERT_THUMBPRINT = "0A9279B5EDE45247BFA89759B5EB020998238926";
        private const string HEADER_SOURCE = "GBET";
        private const string HEADER_USERID = "API_PATRICKITMOTE";
        private const string HEADER_REVISION = "001";

        private const string EndpointUrl = "https://testmisapi.ercot.com/NodalAPI/EWS/";
        private const string EndpointHost = "testmisapi.ercot.com";
        private const int EndpointPort = 443;

        private const string SOAP_ACTION_MARKETTRANSACTIONS =
            "/BusinessService/NodalService.serviceagent/HttpEndPoint/MarketTransactions";

        private const string VERB_CREATE = "create";
        private const string NOUN_BIDSET = "BidSet";

        private const string EwsTransactionsNs = "http://www.ercot.com/schema/2007-06/nodal/ews";
        private const string WcfAddressingNoneNs = "http://schemas.microsoft.com/ws/2005/05/addressing/none";

        private static readonly string[] SimNowEnvVars = new[]
        {
            "ERCOT_MOTE_NOW",
            "ERCOT_SIM_NOW",
            "EWS_SIM_NOW",
        };

        private static readonly TimeZoneInfo CentralTimeZone =
            TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");

        // @george, hard coded path for testing, but the funciton itself is general
        private const string PTP_SOURCE_SP = "JUNO_ALL";
        private const string PTP_SINK_SP = "KEECHI_U1";
        private const string PTP_BID_ID = "PTP01";
        private const decimal PTP_MW = 55.0m;
        private const decimal PTP_MAX_PRICE = 15.00m;

        static async Task Main(string[] args)
        {
            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;

            DateTime? tradingDateArg = ParseTradingDateArg(args);

            Console.WriteLine("=== ERCOT EWS Test Submission (Financial PTP) ===");
            Console.WriteLine("Operation:  MarketTransactions");
            Console.WriteLine("Verb:       " + VERB_CREATE);
            Console.WriteLine("Noun:       " + NOUN_BIDSET);
            Console.WriteLine("Payload:    PTPObligation (DAM)");
            Console.WriteLine("SOAPAction: " + SOAP_ACTION_MARKETTRANSACTIONS);

            var simNowRaw = GetSimNowOverrideRaw();
            if (!string.IsNullOrWhiteSpace(simNowRaw))
                Console.WriteLine("SimNowEnv:  " + simNowRaw);

            if (tradingDateArg.HasValue)
                Console.WriteLine("TradingDay Override: " + tradingDateArg.Value.ToString("yyyy-MM-dd"));

            Console.WriteLine();

            var clientCert = LoadCertFromCurrentUserMyByThumbprint(CERT_THUMBPRINT);
            Console.WriteLine("Using client cert: " + clientCert.Subject);
            Console.WriteLine("Thumbprint: " + clientCert.Thumbprint);
            Console.WriteLine("HasPrivateKey: " + clientCert.HasPrivateKey);

            var serviceCert = FetchServerCertificateViaTls(EndpointHost, EndpointPort, clientCert);
            Console.WriteLine("Server cert: " + serviceCert.Subject);
            Console.WriteLine("Server thumbprint: " + serviceCert.Thumbprint);

            var binding = BuildErcotBinding();
            var endpoint = new EndpointAddress(EndpointUrl);

            var client = new ercot.ews.OperationsClient(binding, endpoint);

            client.ClientCredentials.ClientCertificate.Certificate = clientCert;
            client.ClientCredentials.ServiceCertificate.DefaultCertificate = serviceCert;

            client.ClientCredentials.ServiceCertificate.Authentication.CertificateValidationMode = X509CertificateValidationMode.None;
            client.ClientCredentials.ServiceCertificate.Authentication.RevocationMode = X509RevocationMode.NoCheck;

            var inspector = new SoapActionFixupAndDumpInspector(SOAP_ACTION_MARKETTRANSACTIONS);
            client.Endpoint.EndpointBehaviors.Add(new ErcotClientBehavior(inspector));

            try
            {
                await RunSubmitPtpAsync(client, tradingDateArg);
            }
            catch (FaultException fe)
            {
                Console.WriteLine("Call failed with FaultException:");
                Console.WriteLine("Message: " + fe.Message);
                DumpFault(fe);
            }
            catch (MessageSecurityException mse)
            {
                Console.WriteLine("Call failed with MessageSecurityException:");
                Console.WriteLine(mse);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Call failed:");
                Console.WriteLine(ex);
            }

            try
            {
                if (client.State == CommunicationState.Faulted) client.Abort();
                else client.Close();
            }
            catch { client.Abort(); }

            Console.WriteLine("Press ENTER to exit...");
            Console.ReadLine();
        }

        private static async Task RunSubmitPtpAsync(ercot.ews.OperationsClient client, DateTime? tradingDateOverride)
        {
            XmlElement bidSetElement = BuildBidSetDamPtpObligationPayloadXml(
                sourceSettlementPoint: PTP_SOURCE_SP,
                sinkSettlementPoint: PTP_SINK_SP,
                bidId: PTP_BID_ID,
                mw: PTP_MW,
                maxPrice: PTP_MAX_PRICE,
                tradingDateOverride: tradingDateOverride
            );

            var req = BuildRequestForBidSetSubmission(bidSetElement);

            Console.WriteLine("Submitting BidSet (PTPObligation)...");
            var resp = await client.MarketTransactionsAsync(req);

            Console.WriteLine("MarketTransactionsAsync returned: " + (resp != null ? resp.GetType().FullName : "(null)"));
        }

        private static ercot.ews.RequestMessage BuildRequestForBidSetSubmission(XmlElement bidSetElement)
        {
            var req = new ercot.ews.RequestMessage();
            var header = new ercot.ews.HeaderType();

            SetHeaderField(header, "Verb", VERB_CREATE);
            SetHeaderField(header, "Noun", NOUN_BIDSET);
            SetHeaderField(header, "Revision", HEADER_REVISION);
            SetHeaderField(header, "Source", HEADER_SOURCE);
            SetFirstExistingIfPresent(header, new[] { "UserID", "UserId" }, HEADER_USERID);

            AddReplayDetection(header);
            SetFirstExistingIfPresent(header, new[] { "MessageID", "MessageId" }, Guid.NewGuid().ToString("D"));

            req.Header = header;

            var payload = new ercot.ews.PayloadType();
            SetPayloadChoiceAny(payload, bidSetElement);

            var payloadProp = req.GetType().GetProperty("Payload", BindingFlags.Public | BindingFlags.Instance);
            if (payloadProp == null || !payloadProp.CanWrite)
                throw new InvalidOperationException("RequestMessage.Payload property not found or not writable.");

            payloadProp.SetValue(req, payload);

            return req;
        }

        private static void AddReplayDetection(ercot.ews.HeaderType header)
        {
            var replay = new ercot.ews.ReplayDetectionType();

            var nonceBytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(nonceBytes);
            }
            var nonceValue = Convert.ToBase64String(nonceBytes);

            var createdUtc = DateTime.SpecifyKind(GetNowUtc().UtcDateTime, DateTimeKind.Utc);

            var nonceObj = BuildValueWrapper(typeof(ercot.ews.EncodedString), nonceValue);
            var createdObj = BuildValueWrapper(typeof(ercot.ews.AttributedDateTime), createdUtc);

            SetHeaderField(replay, "Nonce", nonceObj);
            SetHeaderField(replay, "Created", createdObj);
            SetHeaderField(header, "ReplayDetection", replay);
        }

        private static void SetPayloadChoiceAny(ercot.ews.PayloadType payload, XmlElement element)
        {
            var t = payload.GetType();

            var itemsProp = t.GetProperty("Items", BindingFlags.Public | BindingFlags.Instance);
            var choiceProp = t.GetProperty("ItemsElementName", BindingFlags.Public | BindingFlags.Instance);

            if (itemsProp == null || choiceProp == null)
                throw new InvalidOperationException("PayloadType missing Items/ItemsElementName properties.");

            itemsProp.SetValue(payload, new object[] { element });

            var enumArrayType = choiceProp.PropertyType;
            var enumType = enumArrayType.GetElementType();
            if (enumType == null || !enumType.IsEnum)
                throw new InvalidOperationException("ItemsElementName is not an enum array.");

            var anyEnumValue = PickAnyChoiceEnumValue(enumType);

            var arr = Array.CreateInstance(enumType, 1);
            arr.SetValue(anyEnumValue, 0);
            choiceProp.SetValue(payload, arr);
        }

        private static object PickAnyChoiceEnumValue(Type enumType)
        {
            var names = Enum.GetNames(enumType);

            string[] preferred = { "Any", "Item", "AnyElement", "Any1", "Item1" };
            for (int i = 0; i < preferred.Length; i++)
            {
                string p = preferred[i];
                for (int j = 0; j < names.Length; j++)
                {
                    string n = names[j];
                    if (string.Equals(n, p, StringComparison.OrdinalIgnoreCase))
                        return Enum.Parse(enumType, n);
                }
            }

            for (int j = 0; j < names.Length; j++)
            {
                string n = names[j];
                if (n.IndexOf("document", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (n.IndexOf("compressed", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                if (n.IndexOf("any", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("item", StringComparison.OrdinalIgnoreCase) >= 0)
                    return Enum.Parse(enumType, n);
            }

            for (int j = 0; j < names.Length; j++)
            {
                string n = names[j];
                if (n.IndexOf("document", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (n.IndexOf("compressed", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                return Enum.Parse(enumType, n);
            }

            throw new InvalidOperationException("Could not find enum value for xsd:any choice. Values: " + string.Join(", ", names));
        }

        private static XmlElement BuildBidSetDamPtpObligationPayloadXml(
            string sourceSettlementPoint,
            string sinkSettlementPoint,
            string bidId,
            decimal mw,
            decimal maxPrice,
            DateTime? tradingDateOverride)
        {
            var doc = new XmlDocument { PreserveWhitespace = true };

            var nowCentral = GetNowCentral();
            var tradeDate = (tradingDateOverride.HasValue ? tradingDateOverride.Value.Date : nowCentral.Date.AddDays(1));

            var offset = CentralTimeZone.GetUtcOffset(tradeDate);
            var start = new DateTimeOffset(tradeDate.Year, tradeDate.Month, tradeDate.Day, 0, 0, 0, offset);
            var end = start.AddDays(1);

            string dt(DateTimeOffset dto) => dto.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
            string d(DateTime dte) => dte.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            var bidSet = doc.CreateElement("BidSet", EwsTransactionsNs);

            var tradingDate = doc.CreateElement("tradingDate", EwsTransactionsNs);
            tradingDate.InnerText = d(tradeDate);
            bidSet.AppendChild(tradingDate);

            var ptp = doc.CreateElement("PTPObligation", EwsTransactionsNs);

            var ptpStart = doc.CreateElement("startTime", EwsTransactionsNs);
            ptpStart.InnerText = dt(start);
            ptp.AppendChild(ptpStart);

            var ptpEnd = doc.CreateElement("endTime", EwsTransactionsNs);
            ptpEnd.InnerText = dt(end);
            ptp.AppendChild(ptpEnd);

            var ptpMarketType = doc.CreateElement("marketType", EwsTransactionsNs);
            ptpMarketType.InnerText = "DAM";
            ptp.AppendChild(ptpMarketType);

            var ptpSource = doc.CreateElement("source", EwsTransactionsNs);
            ptpSource.InnerText = sourceSettlementPoint ?? "";
            ptp.AppendChild(ptpSource);

            var ptpSink = doc.CreateElement("sink", EwsTransactionsNs);
            ptpSink.InnerText = sinkSettlementPoint ?? "";
            ptp.AppendChild(ptpSink);

            var ptpBidId = doc.CreateElement("bidId", EwsTransactionsNs);
            ptpBidId.InnerText = bidId ?? "PTP01";
            ptp.AppendChild(ptpBidId);

            var capSchedule = doc.CreateElement("CapacitySchedule", EwsTransactionsNs);
            var tmPoint = doc.CreateElement("TmPoint", EwsTransactionsNs);

            var tmTime = doc.CreateElement("time", EwsTransactionsNs);
            tmTime.InnerText = dt(start);
            tmPoint.AppendChild(tmTime);

            var tmEnding = doc.CreateElement("ending", EwsTransactionsNs);
            tmEnding.InnerText = dt(end);
            tmPoint.AppendChild(tmEnding);

            var tmValue1 = doc.CreateElement("value1", EwsTransactionsNs);
            tmValue1.InnerText = mw.ToString("0.##", CultureInfo.InvariantCulture);
            tmPoint.AppendChild(tmValue1);

            capSchedule.AppendChild(tmPoint);
            ptp.AppendChild(capSchedule);

            var maxPriceEl = doc.CreateElement("MaximumPrice", EwsTransactionsNs);

            var mpStart = doc.CreateElement("startTime", EwsTransactionsNs);
            mpStart.InnerText = dt(start);
            maxPriceEl.AppendChild(mpStart);

            var mpEnd = doc.CreateElement("endTime", EwsTransactionsNs);
            mpEnd.InnerText = dt(end);
            maxPriceEl.AppendChild(mpEnd);

            var mpPrice = doc.CreateElement("price", EwsTransactionsNs);
            mpPrice.InnerText = maxPrice.ToString("0.##", CultureInfo.InvariantCulture);
            maxPriceEl.AppendChild(mpPrice);

            ptp.AppendChild(maxPriceEl);

            bidSet.AppendChild(ptp);
            doc.AppendChild(bidSet);
            return bidSet;
        }

        private sealed class ErcotClientBehavior : IEndpointBehavior
        {
            private readonly SoapActionFixupAndDumpInspector _inspector;
            private const string WildcardAction = "*";

            public ErcotClientBehavior(SoapActionFixupAndDumpInspector inspector)
            {
                _inspector = inspector ?? new SoapActionFixupAndDumpInspector(SOAP_ACTION_MARKETTRANSACTIONS);
            }

            public void Validate(ServiceEndpoint endpoint) { }
            public void ApplyDispatchBehavior(ServiceEndpoint endpoint, EndpointDispatcher endpointDispatcher) { }

            public void AddBindingParameters(ServiceEndpoint endpoint, BindingParameterCollection bindingParameters)
            {
                for (int i = bindingParameters.Count - 1; i >= 0; i--)
                {
                    if (bindingParameters[i] is ChannelProtectionRequirements)
                        bindingParameters.RemoveAt(i);
                }

                var req = new ChannelProtectionRequirements();
                var signedBody = new MessagePartSpecification(isBodyIncluded: true);
                signedBody.MakeReadOnly();
                var noParts = MessagePartSpecification.NoParts;

                req.IncomingSignatureParts.AddParts(signedBody, WildcardAction);
                req.IncomingEncryptionParts.AddParts(noParts, WildcardAction);

                req.OutgoingSignatureParts.AddParts(noParts, WildcardAction);
                req.OutgoingEncryptionParts.AddParts(noParts, WildcardAction);

                bindingParameters.Add(req);
            }

            public void ApplyClientBehavior(ServiceEndpoint endpoint, ClientRuntime clientRuntime)
            {
                clientRuntime.ClientMessageInspectors.Add(_inspector);
            }
        }

        private sealed class SoapActionFixupAndDumpInspector : IClientMessageInspector
        {
            private readonly string _soapAction;
            private const string DiagnosticsNs = "http://schemas.microsoft.com/2004/09/ServiceModel/Diagnostics";
            private const int MaxSoapDumpChars = 200_000;

            public SoapActionFixupAndDumpInspector(string soapAction)
            {
                _soapAction = soapAction ?? "";
            }

            public object BeforeSendRequest(ref Message request, IClientChannel channel)
            {
                var http = request.Properties.ContainsKey(HttpRequestMessageProperty.Name)
                    ? (HttpRequestMessageProperty)request.Properties[HttpRequestMessageProperty.Name]
                    : new HttpRequestMessageProperty();

                http.Headers["SOAPAction"] = "\"" + _soapAction + "\"";
                request.Properties[HttpRequestMessageProperty.Name] = http;

                try { request.Headers.Action = _soapAction; } catch { }

                RemoveAllHeadersByName(request, "Action");
                request.Headers.Insert(0, new SimpleStringHeader("Action", WcfAddressingNoneNs, _soapAction, mustUnderstand: false));

                RemoveHeaderIfPresent(request, "ActivityId", DiagnosticsNs);

                Console.WriteLine("HTTP SOAPAction: " + http.Headers["SOAPAction"]);
                Console.WriteLine("WCF Message.Headers.Action (internal): " + (request.Headers.Action ?? "(null)"));

                Console.WriteLine("\n================ OUTGOING SOAP (request) ====================");
                Console.WriteLine(Truncate(MessageToStringPreserve(ref request), MaxSoapDumpChars));
                Console.WriteLine("=============================================================\n");

                return null;
            }

            public void AfterReceiveReply(ref Message reply, object correlationState)
            {
                try
                {
                    string soap = Truncate(MessageToStringPreserve(ref reply), MaxSoapDumpChars);

                    Console.WriteLine("\n================ INCOMING SOAP (reply) ======================");
                    Console.WriteLine(soap);
                    Console.WriteLine("=============================================================\n");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Failed to dump incoming SOAP: " + ex);
                }
            }

            private static string Truncate(string s, int max)
            {
                if (string.IsNullOrEmpty(s)) return s ?? "";
                if (s.Length <= max) return s;
                return s.Substring(0, max) + "\n...(truncated)...";
            }

            private static void RemoveHeaderIfPresent(Message request, string name, string ns)
            {
                for (int i = 0; i < request.Headers.Count; i++)
                {
                    if (request.Headers[i].Name == name && request.Headers[i].Namespace == ns)
                    {
                        request.Headers.RemoveAt(i);
                        return;
                    }
                }
            }

            private static void RemoveAllHeadersByName(Message request, string name)
            {
                for (int i = request.Headers.Count - 1; i >= 0; i--)
                {
                    if (request.Headers[i].Name == name)
                        request.Headers.RemoveAt(i);
                }
            }

            private static string MessageToStringPreserve(ref Message msg)
            {
                var buffer = msg.CreateBufferedCopy(int.MaxValue);
                var copy = buffer.CreateMessage();
                msg = buffer.CreateMessage();

                var sb = new StringBuilder(64 * 1024);
                var settings = new XmlWriterSettings
                {
                    OmitXmlDeclaration = true,
                    Indent = true,
                    NewLineHandling = NewLineHandling.Entitize
                };

                using (var xw = XmlWriter.Create(sb, settings))
                    copy.WriteMessage(xw);

                return sb.ToString();
            }
        }

        private sealed class SimpleStringHeader : MessageHeader
        {
            private readonly string _name;
            private readonly string _ns;
            private readonly string _value;
            private readonly bool _mustUnderstand;

            public SimpleStringHeader(string name, string ns, string value, bool mustUnderstand)
            {
                _name = name;
                _ns = ns;
                _value = value ?? "";
                _mustUnderstand = mustUnderstand;
            }

            public override string Name { get { return _name; } }
            public override string Namespace { get { return _ns; } }
            public override bool MustUnderstand { get { return _mustUnderstand; } }

            protected override void OnWriteHeaderContents(XmlDictionaryWriter writer, MessageVersion messageVersion)
            {
                writer.WriteString(_value);
            }
        }

        private static Binding BuildErcotBinding()
        {
            var msv = PickMessageSecurityVersion();

            var security = SecurityBindingElement.CreateMutualCertificateBindingElement(msv, allowSerializedSigningTokenOnReply: true);

            security.IncludeTimestamp = false;
            security.EnableUnsecuredResponse = true;
            security.LocalClientSettings.DetectReplays = false;

            var asym = security as AsymmetricSecurityBindingElement;
            if (asym != null)
            {
                asym.MessageProtectionOrder = MessageProtectionOrder.SignBeforeEncrypt;
                asym.RequireSignatureConfirmation = false;

                var itp = asym.InitiatorTokenParameters as X509SecurityTokenParameters;
                if (itp != null)
                {
                    itp.InclusionMode = SecurityTokenInclusionMode.AlwaysToRecipient;
                    itp.X509ReferenceStyle = X509KeyIdentifierClauseType.Any;
                }

                var rtp = asym.RecipientTokenParameters as X509SecurityTokenParameters;
                if (rtp != null)
                {
                    rtp.InclusionMode = SecurityTokenInclusionMode.Never;
                    rtp.X509ReferenceStyle = X509KeyIdentifierClauseType.Any;
                }

                asym.AllowSerializedSigningTokenOnReply = true;
            }

            var mv = MessageVersion.CreateVersion(EnvelopeVersion.Soap11, AddressingVersion.None);
            var encoding = new TextMessageEncodingBindingElement(mv, Encoding.UTF8);
            var transport = new HttpsTransportBindingElement { RequireClientCertificate = true };

            return new CustomBinding(security, encoding, transport);
        }

        private static MessageSecurityVersion PickMessageSecurityVersion()
        {
            try
            {
                var t = typeof(MessageSecurityVersion);
                var props = t.GetProperties(BindingFlags.Public | BindingFlags.Static);

                foreach (var p in props)
                {
                    if (p.PropertyType != typeof(MessageSecurityVersion)) continue;
                    var name = p.Name;

                    if (!name.Contains("WSSecurity10")) continue;
                    if (!name.Contains("WSTrustFebruary2005")) continue;
                    if (!name.Contains("WSSecurityPolicy11")) continue;
                    if (!name.Contains("BasicSecurityProfile10")) continue;
                    if (name.Contains("SecureConversation")) continue;

                    var val = (MessageSecurityVersion)p.GetValue(null, null);
                    if (val != null) return val;
                }
            }
            catch { }

            return MessageSecurityVersion.WSSecurity10WSTrustFebruary2005WSSecureConversationFebruary2005WSSecurityPolicy11BasicSecurityProfile10;
        }

        private static DateTime? ParseTradingDateArg(string[] args)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? "";
                if (a.Length == 10 && a[4] == '-' && a[7] == '-')
                {
                    if (DateTime.TryParseExact(a, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        return dt.Date;
                }

                if (a.StartsWith("--date=", StringComparison.OrdinalIgnoreCase))
                {
                    string v = a.Substring("--date=".Length);
                    if (DateTime.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                        return dt.Date;
                }
            }
            return null;
        }

        private static string GetSimNowOverrideRaw()
        {
            foreach (var k in SimNowEnvVars)
            {
                try
                {
                    var v = Environment.GetEnvironmentVariable(k);
                    if (!string.IsNullOrWhiteSpace(v)) return k + "=" + v;
                }
                catch { }
            }
            return null;
        }

        private static DateTimeOffset GetNowCentral()
        {
            foreach (var k in SimNowEnvVars)
            {
                string raw = null;
                try { raw = Environment.GetEnvironmentVariable(k); } catch { raw = null; }
                if (string.IsNullOrWhiteSpace(raw)) continue;

                raw = raw.Trim();

                if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                        DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.RoundtripKind,
                        out var dto))
                {
                    return TimeZoneInfo.ConvertTime(dto, CentralTimeZone);
                }

                if (DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    var off = CentralTimeZone.GetUtcOffset(d);
                    return new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, off);
                }
            }

            return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, CentralTimeZone);
        }

        private static DateTimeOffset GetNowUtc()
        {
            return GetNowCentral().ToUniversalTime();
        }

        private static object BuildValueWrapper(Type wrapperType, object value)
        {
            var obj = Activator.CreateInstance(wrapperType);
            if (obj == null) throw new InvalidOperationException("Failed to create instance of " + wrapperType.FullName);

            var valueProp = wrapperType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
            if (valueProp == null) throw new InvalidOperationException(wrapperType.FullName + " does not have a public Value property.");

            var targetType = Nullable.GetUnderlyingType(valueProp.PropertyType) ?? valueProp.PropertyType;

            if (targetType == typeof(string))
            {
                if (value is DateTime dt)
                {
                    var utc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
                    valueProp.SetValue(obj, utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), null);
                    return obj;
                }

                valueProp.SetValue(obj, value != null ? value.ToString() : null, null);
                return obj;
            }

            if (targetType == typeof(DateTime))
            {
                if (value is DateTime dt2)
                {
                    var utc = dt2.Kind == DateTimeKind.Utc ? dt2 : dt2.ToUniversalTime();
                    valueProp.SetValue(obj, utc, null);
                    return obj;
                }
                throw new InvalidOperationException(wrapperType.FullName + ".Value expects DateTime.");
            }

            valueProp.SetValue(obj, Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture), null);
            return obj;
        }

        private static void SetFirstExistingIfPresent(object obj, string[] candidateNames, object value)
        {
            for (int i = 0; i < candidateNames.Length; i++)
            {
                var name = candidateNames[i];
                var prop = obj.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (prop == null) continue;

                SetValueSmart(obj, prop, value);
                Console.WriteLine("Set " + obj.GetType().Name + "." + prop.Name + " = " + (value ?? "(null)"));
                return;
            }

            Console.WriteLine("None of these properties exist on " + obj.GetType().Name + ": " + string.Join(", ", candidateNames));
        }

        private static void SetHeaderField(object obj, string propertyName, object value)
        {
            var prop = obj.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (prop == null)
                throw new InvalidOperationException(obj.GetType().Name + " does not contain a public property named '" + propertyName + "'.");
            SetValueSmart(obj, prop, value);
        }

        private static void SetValueSmart(object obj, PropertyInfo prop, object value)
        {
            if (value == null) { prop.SetValue(obj, null, null); return; }

            var propType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;

            if (propType.IsInstanceOfType(value)) { prop.SetValue(obj, value, null); return; }
            if (propType == typeof(string)) { prop.SetValue(obj, value.ToString(), null); return; }

            if (propType == typeof(DateTime))
            {
                if (value is DateTime) { prop.SetValue(obj, (DateTime)value, null); return; }
                throw new InvalidOperationException("Property " + prop.Name + " expects DateTime.");
            }

            if (propType == typeof(bool))
            {
                if (value is bool) { prop.SetValue(obj, (bool)value, null); return; }
                prop.SetValue(obj, Convert.ToBoolean(value, CultureInfo.InvariantCulture), null);
                return;
            }

            if (propType.IsEnum)
            {
                prop.SetValue(obj, Enum.Parse(propType, value.ToString(), true), null);
                return;
            }

            throw new InvalidOperationException("Cannot assign " + value.GetType().FullName + " to " + obj.GetType().Name + "." + prop.Name + " (" + prop.PropertyType.FullName + ").");
        }

        private static X509Certificate2 LoadCertFromCurrentUserMyByThumbprint(string thumbprint)
        {
            thumbprint = (thumbprint ?? "").Replace(" ", "").ToUpperInvariant();
            using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadOnly);
                var found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
                if (found.Count == 0) throw new InvalidOperationException("Cert not found in CurrentUser\\My: " + thumbprint);
                if (!found[0].HasPrivateKey) throw new InvalidOperationException("Cert has no private key.");
                return found[0];
            }
        }

        private static X509Certificate2 FetchServerCertificateViaTls(string host, int port, X509Certificate2 clientCert)
        {
            using (var tcp = new TcpClient(host, port))
            using (var ssl = new SslStream(tcp.GetStream(), false, (sender, cert, chain, errors) => true))
            {
                var clientCerts = new X509CertificateCollection();
                clientCerts.Add(clientCert);

                ssl.AuthenticateAsClient(host, clientCerts, SslProtocols.Tls12, checkCertificateRevocation: false);

                var remote = ssl.RemoteCertificate;
                if (remote == null) throw new InvalidOperationException("Server did not present a certificate.");
                return new X509Certificate2(remote);
            }
        }

        private static void DumpFault(FaultException fe)
        {
            try
            {
                var mf = fe.CreateMessageFault();

                Console.WriteLine("Fault Code: " + (mf.Code != null ? mf.Code.Name : "(null)") + " / " + (mf.Code != null ? mf.Code.Namespace : ""));
                Console.WriteLine("Fault Reason: " + (mf.Reason != null ? mf.Reason.ToString() : "(null)"));

                var sb = new StringBuilder(64 * 1024);
                using (var xw = XmlWriter.Create(sb, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = true }))
                {
                    mf.WriteTo(xw, EnvelopeVersion.Soap11);
                }

                Console.WriteLine("\n================ SOAP FAULT (full) =========================");
                Console.WriteLine(sb.ToString());
                Console.WriteLine("============================================================\n");
            }
            catch (Exception dumpEx)
            {
                Console.WriteLine("Failed to dump fault detail: " + dumpEx);
            }
        }
    }
}