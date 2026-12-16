// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace WDAC_Wizard.Tests
{
    [Collection("BinaryPolicyConverter")]
    public class CertificateRuleTests : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("WizardCertificate_");
        private readonly SiPolicy policy;

        /// <summary>Starts each test with the same empty signing scenarios used for generated rules.</summary>
        public CertificateRuleTests()
        {
            Logger.NewLogger(directory.FullName);
            policy = Helper.DeserializeXMLtoPolicy(Path.Combine(AppContext.BaseDirectory, "Templates", "EmptyWDAC.xml"));
        }

        /// <summary>Releases the log before deleting the test's public certificates and policy files.</summary>
        public void Dispose()
        {
            Logger.Log.CloseLogger();
            directory.Delete(true);
        }

        /// <summary>Exports only the public certificate, including for the passwordless PFX case.</summary>
        private PolicyCustomRules CertificateRule(X509Certificate2 certificate, string extension = ".cer")
        {
            string path = Path.Combine(directory.FullName, "test certificate" + extension);
            using var publicOnly = new X509Certificate2(certificate.RawData);
            if (extension == ".pem")
            {
                File.WriteAllText(path, publicOnly.ExportCertificatePem());
            }
            else
            {
                File.WriteAllBytes(path, extension == ".pfx" ? publicOnly.Export(X509ContentType.Pfx) : publicOnly.RawData);
            }

            return new PolicyCustomRules { Type = PolicyCustomRules.RuleType.Certificate, ReferenceFile = path };
        }

        /// <summary>Creates a temporary RSA certificate with a quoted common name and the requested signature padding.</summary>
        private PolicyCustomRules RsaRule(RSASignaturePadding padding)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=\"Example, Inc.\", O=Example", key, HashAlgorithmName.SHA256, padding);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            return CertificateRule(certificate);
        }

        /// <summary>Checks per-scenario signer identity and the user-only CI reference for both permissions.</summary>
        [Theory]
        [InlineData(true, false, false)]
        [InlineData(true, false, true)]
        [InlineData(false, true, false)]
        [InlineData(false, true, true)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        [InlineData(false, false, false)]
        [InlineData(false, false, true)]
        public void CertificateRule_UsesDistinctSignersForSelectedScenarios(bool user, bool kernel, bool deny)
        {
            var rule = RsaRule(RSASignaturePadding.Pkcs1);
            rule.SigningScenarioCheckStates.umciEnabled = user;
            rule.SigningScenarioCheckStates.kmciEnabled = kernel;
            rule.Permission = deny ? PolicyCustomRules.RulePermission.Deny : PolicyCustomRules.RulePermission.Allow;
            PolicyHelper.AddCertificateRule(rule, policy);

            Assert.Equal((user ? 1 : 0) + (kernel ? 1 : 0), policy.Signers.Length);
            Assert.Equal(user ? 1 : 0, policy.CiSigners.Length);
            var ids = new HashSet<string>();
            foreach (var scenario in policy.SigningScenarios)
            {
                var product = scenario.ProductSigners;
                var allowed = product.AllowedSigners?.AllowedSigner ?? [];
                var denied = product.DeniedSigners?.DeniedSigner ?? [];
                bool selected = scenario.Value == 12 ? user : kernel;
                Assert.Equal(selected && !deny ? 1 : 0, allowed.Length);
                Assert.Equal(selected && deny ? 1 : 0, denied.Length);
                if (!selected)
                {
                    continue;
                }

                string id = deny ? denied[0].SignerId : allowed[0].SignerId;
                Assert.True(ids.Add(id));
                var signer = Assert.Single(policy.Signers, s => s.ID == id);
                Assert.Equal("Example, Inc.", signer.Name);
                Assert.Equal(CertEnumType.TBS, signer.CertRoot.Type);
                Assert.Null(signer.CertPublisher);
                Assert.Equal(scenario.Value == 12, policy.CiSigners.Any(s => s.SignerId == id));
            }
        }

        /// <summary>Verifies the generated digest against the certificate signature rather than recomputing it with the implementation.</summary>
        [Theory]
        [InlineData(".cer", "SHA256", false)]
        [InlineData(".crt", "SHA384", false)]
        [InlineData(".pem", "SHA512", false)]
        [InlineData(".pfx", "SHA256", false)]
        [InlineData(".cer", "SHA256", true)]
        [InlineData(".cer", "SHA384", true)]
        [InlineData(".cer", "SHA512", true)]
        public void CertificateRule_UsesSignatureDigestAndSubjectFallback(string extension, string hash, bool ellipticCurve)
        {
            const string subject = "O=Wizard Test";
            var algorithm = new HashAlgorithmName(hash);
            using var rsa = ellipticCurve ? null : RSA.Create(2048);
            using var ec = ellipticCurve ? ECDsa.Create() : null;
            var request = ellipticCurve
                ? new CertificateRequest(subject, ec!, algorithm)
                : new CertificateRequest(subject, rsa!, algorithm, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var rule = CertificateRule(certificate, extension);
            Assert.True(Helper.IsValidCertificateFile(rule.ReferenceFile));
            PolicyHelper.AddCertificateRule(rule, policy);

            var signer = Assert.Single(policy.Signers);
            Assert.Equal(subject, signer.Name);
            var reader = new AsnReader(certificate.RawData, AsnEncodingRules.DER).ReadSequence();
            reader.ReadEncodedValue(); // TBSCertificate
            reader.ReadEncodedValue(); // Signature algorithm
            byte[] signature = reader.ReadBitString(out _);
            Assert.True(ellipticCurve
                ? ec!.VerifyHash(signer.CertRoot.Value, signature, DSASignatureFormat.Rfc3279DerSequence)
                : rsa!.VerifyHash(signer.CertRoot.Value, signature, algorithm, RSASignaturePadding.Pkcs1));
        }

        /// <summary>Checks that adding another rule preserves existing IDs and produces a compilable policy.</summary>
        [Fact]
        public void CertificateRule_RepeatedRulesPreserveExistingReferencesAndCompile()
        {
            var rule = RsaRule(RSASignaturePadding.Pkcs1);
            PolicyHelper.AddCertificateRule(rule, policy);
            // Simulate an existing signer whose ID matches the next generated ID.
            string userId = $"ID_SIGNER_S_{PolicyHelper.cSigners}";
            Assert.Single(policy.Signers).ID = userId;
            Assert.Single(policy.CiSigners).SignerId = userId;
            var user = Assert.Single(policy.SigningScenarios, s => s.Value == 12);
            Assert.Single(user.ProductSigners.AllowedSigners.AllowedSigner).SignerId = userId;
            rule.SigningScenarioCheckStates = new PolicyCustomRules.SigningScenarioStates { kmciEnabled = true };
            PolicyHelper.AddCertificateRule(rule, policy);
            Assert.Equal(2, policy.Signers.Length);
            Assert.Distinct(policy.Signers.Select(s => s.ID));
            Assert.Equal(userId, Assert.Single(policy.CiSigners).SignerId);
            string path = Path.Combine(directory.FullName, "output.xml");
            Helper.SerializePolicytoXML(policy, path);
            string binary = BinaryPolicyConverter.CompilePolicyBinary(path);
            Assert.NotNull(Microsoft.Security.CodeIntegrity.Policy.ParseToSiPolicy(File.ReadAllBytes(binary)));
        }

        /// <summary>Ensures unsupported RSA-PSS input is reported rather than silently dropping a requested deny rule.</summary>
        [Fact]
        public void CertificateRule_RejectsUnsupportedSignatureBeforeChangingPolicy()
        {
            var rule = RsaRule(RSASignaturePadding.Pss);
            rule.Permission = PolicyCustomRules.RulePermission.Deny;
            Assert.False(Helper.IsValidCertificateFile(rule.ReferenceFile));
            var error = Assert.Throws<InvalidDataException>(() => PolicyHelper.AddCertificateRule(rule, policy));
            Assert.IsType<NotSupportedException>(error.InnerException);
            Assert.Contains(rule.ReferenceFile, error.Message);
            Assert.Empty(policy.Signers);
            Assert.Empty(policy.CiSigners);
        }

        /// <summary>Checks the build-time error when a selected certificate disappears or becomes unreadable.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void CertificateRule_RejectsMissingOrMalformedInput(bool missing)
        {
            var rule = new PolicyCustomRules
            {
                Type = PolicyCustomRules.RuleType.Certificate,
                ReferenceFile = Path.Combine(directory.FullName, "invalid.cer")
            };
            if (!missing)
            {
                File.WriteAllText(rule.ReferenceFile, "not a certificate");
            }
            Assert.False(Helper.IsValidCertificateFile(rule.ReferenceFile));
            var error = Assert.Throws<InvalidDataException>(() => PolicyHelper.AddCertificateRule(rule, policy));
            Assert.Contains(rule.ReferenceFile, error.Message);
            Assert.Empty(policy.Signers);
            Assert.Empty(policy.CiSigners);
        }
    }
}
