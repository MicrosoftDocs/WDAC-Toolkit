// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

namespace WDAC_Wizard.Tests
{
    [Collection("BinaryPolicyConverter")]
    public class PolicyOperationsTests : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("WizardPolicy_");
        private const string Legacy = "DefaultWindows_Audit - SingleFormat.xml";
        private const string Base = "DefaultWindows_Audit.xml";
        private const string Supplemental = "Empty_Supplemental.xml";
        private const string Tagging = "AppIdTagging.xml";

        /// <summary>Isolates each test's Wizard log alongside its temporary policies.</summary>
        public PolicyOperationsTests() => Logger.NewLogger(directory.FullName);

        /// <summary>Releases the log file before deleting the test's policy copies and outputs.</summary>
        public void Dispose()
        {
            Logger.Log.CloseLogger();
            directory.Delete(true);
        }

        /// <summary>Creates a writable copy so a test can modify a policy without changing the shipped template.</summary>
        private string Template(string name)
        {
            string path = Path.Combine(directory.FullName, name);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Templates", name), path);
            return path;
        }

        /// <summary>Reads the merged file back through the Wizard to check the serialized policy, not just the in-memory result.</summary>
        private SiPolicy Merge(params string[] paths)
        {
            string output = Path.Combine(directory.FullName, "merged.xml");
            PolicyHelper.MergePolicies(paths, output);
            return Assert.IsType<SiPolicy>(Helper.DeserializeXMLtoPolicy(output));
        }

        /// <summary>Checks deployment filenames and decoded rules because equivalent compilers can emit different bytes.</summary>
        [Theory]
        [InlineData(Legacy)]
        [InlineData(Base)]
        [InlineData(Supplemental)]
        [InlineData(Tagging)]
        public void Compile_PreservesIdentityAndRuleContent(string template)
        {
            string path = Template(template);
            var original = Helper.DeserializeXMLtoPolicy(path);
            string output = BinaryPolicyConverter.CompilePolicyBinary(path);

            Assert.Equal(template == Legacy ? "SiPolicy.p7b" : $"{original.PolicyID}.cip", Path.GetFileName(output));
            var result = Microsoft.Security.CodeIntegrity.Policy.ParseToSiPolicy(File.ReadAllBytes(output));
            Assert.Equal(Guid.Parse(original.PolicyID ?? original.PolicyTypeID), Guid.Parse(result.PolicyID));
            Assert.Equal(Guid.Parse(original.BasePolicyID ?? original.PolicyTypeID), Guid.Parse(result.BasePolicyID));
            Assert.Equal(original.VersionEx, result.VersionEx);
            Assert.Equal(original.Signers.Length, result.Signers?.Length ?? 0);
            Assert.Equal(original.FileRules.Length, result.FileRules?.Length ?? 0);
            if (template == Base || template == Legacy)
            {
                Assert.NotNull(result.FileRules);
                var rule = Assert.IsType<Microsoft.Security.CodeIntegrity.FileAttrib>(Assert.Single(result.FileRules));
                Assert.Equal("RefreshPolicy.exe", rule.FileName);
                Assert.Equal("10.0.19042.0", rule.MinimumFileVersion);
                Assert.True(rule.MaximumFileVersion is null or "65535.65535.65535.65535");
            }
        }

        /// <summary>Checks that a fresh base identity survives serialization without changing the template's rules or settings.</summary>
        [Theory]
        [InlineData(Legacy)]
        [InlineData(Base)]
        [InlineData(Supplemental)]
        public void Reset_CreatesNewMultiPolicyBaseWithoutChangingRulesOrSettings(string template)
        {
            string path = Template(template);
            var original = Helper.DeserializeXMLtoPolicy(path);
            var policy = Helper.DeserializeXMLtoPolicy(path);
            PolicyHelper.ResetBasePolicyId(policy);
            Helper.SerializePolicytoXML(policy, path);
            var result = Helper.DeserializeXMLtoPolicy(path);

            Assert.True(result.PolicyTypeSpecified);
            Assert.Equal(global::PolicyType.BasePolicy, result.PolicyType);
            Assert.Null(result.PolicyTypeID);
            Assert.Equal(result.PolicyID, result.BasePolicyID);
            Assert.NotEqual(Guid.Empty, Guid.ParseExact(result.PolicyID, "B"));
            Assert.NotEqual(original.PolicyID, result.PolicyID);
            Assert.NotEqual(original.BasePolicyID, result.PolicyID);
            Assert.Equivalent(original.Rules, result.Rules, strict: true);
            Assert.Equivalent(original.Signers, result.Signers, strict: true);
            Assert.Equivalent(original.Settings, result.Settings, strict: true);
        }

        /// <summary>Checks first-input precedence and follows merged references back to their definitions across policy formats.</summary>
        [Theory]
        [InlineData(Legacy, "AllowMicrosoft.xml")]
        [InlineData("AllowMicrosoft.xml", Legacy)]
        [InlineData(Supplemental, Base)]
        [InlineData(Base, "AllowMicrosoft.xml")]
        public void Merge_FirstIdentityAndSettingsWinButOptionsAndRulesCombine(string left, string right)
        {
            string first = Template(left), second = Template(right);
            var a = Helper.DeserializeXMLtoPolicy(first);
            var b = Helper.DeserializeXMLtoPolicy(second);
            var result = Merge(first, second);

            Assert.Equal(a.PolicyTypeSpecified, result.PolicyTypeSpecified);
            Assert.Equal(a.PolicyType, result.PolicyType);
            Assert.Equal(a.PolicyID, result.PolicyID);
            Assert.Equal(a.BasePolicyID, result.BasePolicyID);
            Assert.Equal(a.PolicyTypeID, result.PolicyTypeID);
            Assert.Equal(a.VersionEx, result.VersionEx);
            Assert.Equal(a.Rules.Concat(b.Rules).Select(r => r.Item).Distinct(), result.Rules.Select(r => r.Item));
            var settings = a.Settings.Concat(b.Settings).DistinctBy(s => (s.Provider, s.Key, s.ValueName));
            Assert.Equivalent(settings.ToArray(), result.Settings, strict: true);
            Assert.Equal(left == Supplemental ? 32 : 46, result.Signers.Length);
            Assert.Equal(2, result.SigningScenarios.Length);
            var signerIds = result.Signers.Select(s => s.ID).ToHashSet();
            Assert.Equal(result.Signers.Length, signerIds.Count);
            Assert.Equal(left == Supplemental ? 2 : 3, result.CiSigners.Length);
            Assert.All(result.CiSigners, s => Assert.Contains(s.SignerId, signerIds));
            Assert.All(result.SigningScenarios.SelectMany(s => s.ProductSigners.AllowedSigners.AllowedSigner),
                s => Assert.Contains(s.SignerId, signerIds));
            Assert.All(result.Signers.SelectMany(s => s.CertEKU ?? []),
                e => Assert.Contains(result.EKUs, eku => eku.ID == e.ID));
            var file = Assert.IsType<FileAttrib>(Assert.Single(result.FileRules));
            Assert.Equal(file.ID, Assert.Single(result.Signers.SelectMany(s => s.FileAttribRef ?? [])).RuleID);
        }

        /// <summary>Distinguishes a reused rule ID from a repeated rule and checks that the first AppID tag value wins.</summary>
        [Fact]
        public void Merge_CollidingRuleIdsAndAppIdKeysKeepDistinctRulesAndFirstTag()
        {
            string first = Template(Tagging);
            string second = Path.Combine(directory.FullName, "other.xml");
            File.WriteAllText(second, File.ReadAllText(first).Replace("*.dll", "*.exe").Replace("Value=\"True\"", "Value=\"False\""));
            var result = Merge(first, second, first);

            var scenario = Assert.Single(result.SigningScenarios, s => s.Value == 12);
            Assert.Equal("True", Assert.Single(scenario.AppIDTags.AppIDTag).Value);
            var rules = result.FileRules.Cast<Allow>().ToDictionary(r => r.ID, r => r.FilePath);
            Assert.Equal(2, rules.Count);
            Assert.Equal(new[] { "*.dll", "*.exe" }, scenario.ProductSigners.FileRulesRef.FileRuleRef.Select(r => rules[r.RuleID]));
        }

        /// <summary>Checks that a shared publisher covers both files without duplicating its CI signer entry.</summary>
        [Fact]
        public void Merge_SamePublisherCombinesFileAttributesAndCiSignerReferences()
        {
            string first = Template(Base);
            string second = Path.Combine(directory.FullName, "other.xml");
            File.WriteAllText(second, File.ReadAllText(first).Replace("RefreshPolicy.exe", "Other.exe"));
            var result = Merge(first, second);

            Assert.Equal(32, result.Signers.Length);
            Assert.Equal(9, result.EKUs.Length);
            var signer = Assert.Single(result.Signers, s => s.FileAttribRef?.Length > 0);
            var rules = result.FileRules.Cast<FileAttrib>().ToDictionary(r => r.ID, r => r.FileName);
            Assert.Equal(new[] { "RefreshPolicy.exe", "Other.exe" }, signer.FileAttribRef.Select(r => rules[r.RuleID]));
            Assert.Single(result.CiSigners, s => s.SignerId == signer.ID);
        }

        /// <summary>Compares the shipped blocklists with ConfigCI's per-scenario counts and checks for duplicate deny hashes.</summary>
        [Fact]
        public void Merge_BlocklistsRetainKernelAndUserDenyRulesWithoutDuplicateHashes()
        {
            var result = Merge(Template(Base), Template("Recommended_Driver_Blocklist.xml"),
                Template("Recommended_UserMode_Blocklist.xml"));
            var kernel = Assert.Single(result.SigningScenarios, s => s.Value == 131);
            var user = Assert.Single(result.SigningScenarios, s => s.Value == 12);
            Assert.Equal(194, kernel.ProductSigners.DeniedSigners.DeniedSigner.Length);
            Assert.Equal(1654, kernel.ProductSigners.FileRulesRef.FileRuleRef.Length);
            Assert.Equal(565, user.ProductSigners.FileRulesRef.FileRuleRef.Length);
            Assert.Equal(2365, result.FileRules.Length);
            var denies = result.FileRules.OfType<Deny>().ToDictionary(r => r.ID);
            foreach (var scenario in result.SigningScenarios)
            {
                var hashes = scenario.ProductSigners.FileRulesRef.FileRuleRef
                    .Where(r => denies.ContainsKey(r.RuleID) && denies[r.RuleID].Hash != null)
                    .Select(r => Convert.ToHexString(denies[r.RuleID].Hash)).ToArray();
                Assert.NotEmpty(hashes);
                Assert.Distinct(hashes);
            }
        }

        /// <summary>Checks that sharing a signer across kernel and user mode preserves each scenario's allow list.</summary>
        [Fact]
        public void Merge_SharedSignersAreMatchedIndependentlyPerScenario()
        {
            var result = Merge(Template(Base), Template("SignedReputable.xml"));
            Assert.Equal(43, result.Signers.Length);
            var kernel = Assert.Single(result.SigningScenarios, s => s.Value == 131);
            var user = Assert.Single(result.SigningScenarios, s => s.Value == 12);
            Assert.Equal(15, kernel.ProductSigners.AllowedSigners.AllowedSigner.Length);
            Assert.Equal(31, user.ProductSigners.AllowedSigners.AllowedSigner.Length);
            var binary = BinaryPolicyConverter.CompilePolicyBinary(Path.Combine(directory.FullName, "merged.xml"));
            Assert.NotNull(Microsoft.Security.CodeIntegrity.Policy.ParseToSiPolicy(File.ReadAllBytes(binary)));
        }

        /// <summary>Checks that a dangling rule reference leaves the destination intact even when it is also an input.</summary>
        [Fact]
        public void Merge_MissingReferenceDoesNotOverwriteOutput()
        {
            string source = Template(Tagging);
            File.WriteAllText(source, File.ReadAllText(source).Replace("RuleID=\"ID_ALLOW_DLL\"", "RuleID=\"ID_ALLOW_MISSING\""));
            string output = Template(Base);
            string before = File.ReadAllText(output);
            Assert.Throws<InvalidDataException>(() => PolicyHelper.MergePolicies(new[] { output, source }, output));
            Assert.Equal(before, File.ReadAllText(output));
        }

        /// <summary>Uses a base-only option in a supplemental policy to exercise compilation failure with an existing binary.</summary>
        [Fact]
        public void Compile_RejectedPolicyDoesNotReplacePreviousBinaryOrReportSuccess()
        {
            string path = Template(Supplemental);
            string output = BinaryPolicyConverter.CompilePolicyBinary(path);
            byte[] before = File.ReadAllBytes(output);
            File.WriteAllText(path, File.ReadAllText(path).Replace("</Rules>",
                "<Rule><Option>Enabled:Allow Supplemental Policies</Option></Rule></Rules>"));
            Assert.Empty(BinaryPolicyConverter.CompilePolicyBinary(path));
            Assert.Equal(before, File.ReadAllBytes(output));
        }

        /// <summary>Follows each denied signer's exception to its original file despite ID collisions between policies.</summary>
        [Fact]
        public void Merge_RemapsDeniedSignerExceptionsAndDeduplicatesDirectRules()
        {
            string first = Template("EmptyWDAC.xml");
            string second = Path.Combine(directory.FullName, "second.xml");
            string xml = File.ReadAllText(first)
                .Replace("<FileRules />", """
                    <FileRules><Allow ID="ID_ALLOW_A" FileName="one.exe"/><Deny ID="ID_DENY_D" FileName="bad.exe"/></FileRules>
                    """)
                .Replace("<Signers />", """
                    <Signers><Signer Name="test" ID="ID_SIGNER_A"><CertRoot Type="Wellknown" Value="05"/></Signer></Signers>
                    """)
                .Replace("<ProductSigners />", """
                    <ProductSigners>
                      <DeniedSigners><DeniedSigner SignerId="ID_SIGNER_A"><ExceptAllowRule AllowRuleID="ID_ALLOW_A"/></DeniedSigner></DeniedSigners>
                      <FileRulesRef><FileRuleRef RuleID="ID_DENY_D"/></FileRulesRef>
                    </ProductSigners>
                    """);
            File.WriteAllText(first, xml);
            File.WriteAllText(second, xml.Replace("one.exe", "two.exe").Replace("Value=\"05\"", "Value=\"06\""));
            var result = Merge(first, second);

            var exceptions = result.FileRules.OfType<Allow>().ToDictionary(r => r.ID, r => r.FileName);
            var deny = Assert.Single(result.FileRules.OfType<Deny>());
            var roots = result.Signers.ToDictionary(s => s.ID, s => Assert.Single(s.CertRoot.Value));
            foreach (var scenario in result.SigningScenarios)
            {
                var product = scenario.ProductSigners;
                Assert.Equal(deny.ID, Assert.Single(product.FileRulesRef.FileRuleRef).RuleID);
                var byRoot = product.DeniedSigners.DeniedSigner.ToDictionary(s => roots[s.SignerId],
                    s => exceptions[Assert.Single(s.ExceptAllowRule).AllowRuleID]);
                Assert.Equal("one.exe", byRoot[5]);
                Assert.Equal("two.exe", byRoot[6]);
            }
        }

        /// <summary>Distinguishes event log ID renewal from converting a template to a new base policy.</summary>
        [Fact]
        public void ResetPolicyGuid_EventLogResetKeepsSupplementalLinkAndSkipsLegacy()
        {
            var supplemental = Helper.DeserializeXMLtoPolicy(Template(Supplemental));
            string parent = supplemental.BasePolicyID, id = supplemental.PolicyID;
            PolicyHelper.ResetPolicyGuid(supplemental);
            Assert.NotEqual(id, supplemental.PolicyID);
            Assert.Equal(parent, supplemental.BasePolicyID);
            var legacy = Helper.DeserializeXMLtoPolicy(Template(Legacy));
            PolicyHelper.ResetPolicyGuid(legacy);
            Assert.Null(legacy.PolicyID);
            Assert.Null(legacy.BasePolicyID);
            Assert.NotNull(legacy.PolicyTypeID);
        }

        /// <summary>Guards the in-memory merge used by generated rules, where the destination owns the options and settings.</summary>
        [Fact]
        public void ObjectMerge_PreservesDestinationMetadataAndAddsGeneratedRules()
        {
            var destination = Helper.DeserializeXMLtoPolicy(Template(Base));
            var generated = Helper.DeserializeXMLtoPolicy(Template(Tagging));
            var rules = destination.Rules;
            var settings = destination.Settings;
            var result = PolicyHelper.MergePolicies(generated, destination);

            Assert.Same(destination, result);
            Assert.Same(rules, result.Rules);
            Assert.Same(settings, result.Settings);
            var allow = Assert.Single(result.FileRules.OfType<Allow>());
            var user = Assert.Single(result.SigningScenarios, s => s.Value == 12);
            Assert.Equal(allow.ID, Assert.Single(user.ProductSigners.FileRulesRef.FileRuleRef).RuleID);
        }
    }
}
