using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SMEngine;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace SMEngineUnitTest
{
    [TestClass]
    public class TrackerAndAuthTests
    {
        private static JObject ParseJsonRaw(string json)
        {
            using (var sr = new StringReader(json))
            using (var reader = new JsonTextReader(sr) { DateParseHandling = DateParseHandling.None })
            {
                return JObject.Load(reader);
            }
        }

        [TestMethod]
        public void TrackerNotes_ToJson_ProducesValidJsonForAllFieldCombinations()
        {
            // Regression test: previously imageCounter omitted `first = false;`, producing invalid JSON
            // when UptimeSeconds and version were null and a subsequent field (e.g. buildDate) was set.
            var counterAndBuildDate = new TrackerNotes
            {
                imageCounter = 123,
                buildDate = "2026-12-04T00:00:00Z",
                triggeredBy = "shutdown",
                startMode = "manual"
            };
            var parsed1 = ParseJsonRaw(counterAndBuildDate.ToJson());
            Assert.AreEqual("123", (string)parsed1["imageCounter"]);
            Assert.AreEqual("2026-12-04T00:00:00Z", (string)parsed1["buildDate"]);
            Assert.AreEqual("shutdown", (string)parsed1["triggeredBy"]);
            Assert.AreEqual("manual", (string)parsed1["startMode"]);

            // All fields populated
            var full = new TrackerNotes
            {
                UptimeSeconds = 3600,
                version = "2.1.0.0",
                imageCounter = 999,
                buildDate = "2026-12-04T00:00:00Z",
                triggeredBy = "weekly-uptime",
                startMode = "screensaver"
            };
            var parsed2 = ParseJsonRaw(full.ToJson());
            Assert.AreEqual(3600L, (long)parsed2["uptimeSeconds"]);
            Assert.AreEqual("2.1.0.0", (string)parsed2["version"]);
            Assert.AreEqual("999", (string)parsed2["imageCounter"]);

            // Empty notes
            var empty = new TrackerNotes();
            var parsed3 = ParseJsonRaw(empty.ToJson());
            Assert.AreEqual(0, parsed3.Count);
        }

        [TestMethod]
        public void Tracker_BuildPayload_EscapesQuotesAndBackslashesIntoValidJson()
        {
            var tracker = new Tracker(
                new TrackerDetails { AppName = "app", Host = "host", Username = "user", LaunchMode = "manual" },
                sendOverride: (e, p, t) => Task.CompletedTask,
                sendInitialStartupPing: false);
            try
            {
                var payload = tracker.BuildPayload(new TrackerDetails
                {
                    AppName = "andy\"Saver",
                    Host = @"CORP\PC-1",
                    Username = "user\"name",
                    Notes = new TrackerNotes
                    {
                        UptimeSeconds = 5,
                        triggeredBy = "manual"
                    }
                });

                var json = JObject.Parse(payload);
                Assert.AreEqual("andy\"Saver", (string)json["appName"]);
                Assert.AreEqual(@"CORP\PC-1", (string)json["host"]);
                Assert.AreEqual("user\"name", (string)json["username"]);
                Assert.AreEqual(5L, (long)json["notes"]["uptimeSeconds"]);
                Assert.AreEqual("manual", (string)json["notes"]["triggeredBy"]);
            }
            finally
            {
                tracker.Dispose();
            }
        }

        [TestMethod]
        public void Authenticator_EncryptDecrypt_RoundTripsSuccessfully()
        {
            const string secret = "oauth-secret-token-!@#$%^&*()_+-=12345";
            var cipher = Authenticator.Encrypt(secret, CSMEngine.Salt);

            Assert.IsFalse(string.IsNullOrEmpty(cipher));
            Assert.AreNotEqual(secret, cipher);

            var plain = Authenticator.Decrypt(cipher, CSMEngine.Salt);
            Assert.AreEqual(secret, plain);
        }

        [TestMethod]
        public void Authenticator_HandlesNullAndEmptyInputs()
        {
            Assert.IsNull(Authenticator.Encrypt(null, CSMEngine.Salt));
            Assert.IsNull(Authenticator.Decrypt(null, CSMEngine.Salt));
            Assert.IsNull(Authenticator.Decrypt(string.Empty, CSMEngine.Salt));
        }

        [TestMethod]
        public void Authenticator_WrongSalt_ThrowsCryptographicException()
        {
            var cipher = Authenticator.Encrypt("my-token", CSMEngine.Salt);
            Assert.ThrowsException<CryptographicException>(() => Authenticator.Decrypt(cipher, CSMEngine.Salt + 1));
        }
    }
}
