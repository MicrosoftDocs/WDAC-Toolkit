// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace WDAC_Wizard
{
    /// <summary>
    /// Merges independent App Control policies as XML to preserve rule attributes
    /// and EKU value spelling that the Wizard's generated types may not retain.
    /// </summary>
    internal static class PolicyFileMerger
    {
        private static readonly XNamespace NS = "urn:schemas-microsoft-com:sipolicy";

        /// <summary>
        /// Keeps the first policy's identity and version, combines rule options, and
        /// resolves each file's references before merging signing scenarios.
        /// </summary>
        /// <param name="paths">XML files in precedence order. The first value wins for duplicate settings.</param>
        /// <returns>The merged SiPolicy element, ready to save.</returns>
        /// <exception cref="ArgumentException">No input paths were supplied.</exception>
        /// <exception cref="InvalidDataException">A required policy element or referenced definition is missing, or scenario IDs conflict.</exception>
        internal static XElement Merge(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0)
            {
                throw new ArgumentException("At least one policy is required.", nameof(paths));
            }

            var policies = paths.Select(Load).ToArray();
            var first = policies[0];
            var result = new XElement(first.Name, first.Attributes(),
                first.Elements().Where(e => e.Name.LocalName is "VersionEx" or "PlatformID" or
                    "PolicyID" or "BasePolicyID" or "PolicyTypeID"));
            // Preserve input order so the first matching entry wins when removing duplicates.
            IEnumerable<XElement> Entries(string section) => policies.Elements(NS + section).Elements();

            var ekus = new Definitions("EKUs");
            var files = new Definitions("FileRules");
            var signers = new Definitions("Signers");
            for (int i = 0; i < policies.Length; i++)
            {
                var policy = policies[i];
                // Resolve each reference in its own input before combining definitions.
                // File and EKU references are part of signer identity, not vice versa.
                policy.Elements(NS + "CiSigners").Remove();
                var signerRefs = policy.Descendants().Attributes("SignerId").ToLookup(a => a.Value);
                policy.Elements(NS + "Signers").Elements()
                    .Where(s => !signerRefs.Contains((string)s.Attribute("ID"))).Remove();
                ekus.Remap(policy, i, policy.Descendants(NS + "CertEKU").Attributes("ID"));
                files.Remap(policy, i, policy.Descendants().Attributes()
                    .Where(a => a.Name.LocalName is "RuleID" or "AllowRuleID" or "DenyRuleID"));
                signers.Remap(policy, i, signerRefs.SelectMany(g => g));
            }

            var scenarios = MergeScenarios(Entries("SigningScenarios").ToArray());
            var userSigners = scenarios.Elements().Where(s => (string)s.Attribute("Value") == "12")
                .Descendants().Attributes("SignerId").Select(a => a.Value).ToHashSet();
            var ciSigners = signers.Values.Where(s => userSigners.Contains((string)s.Attribute("ID"))
                && (string)s.Element(NS + "CertRoot")?.Attribute("Type") == "TBS");

            result.Add(new XElement(NS + "Rules", Entries("Rules").DistinctBy(r => r.Value)),
                new XElement(NS + "EKUs", ekus.Values),
                new XElement(NS + "FileRules", files.Values),
                new XElement(NS + "Signers", signers.Values),
                scenarios,
                new XElement(NS + "UpdatePolicySigners", Entries("UpdatePolicySigners").DistinctBy(SignerId)),
                new XElement(NS + "CiSigners", ciSigners.Select(s =>
                    new XElement(NS + "CiSigner", new XAttribute("SignerId", s.Attribute("ID").Value)))),
                new XElement(NS + "HvciOptions", 0));

            AddSection("Settings", Entries("Settings").DistinctBy(s =>
                ((string)s.Attribute("Provider"), (string)s.Attribute("Key"), (string)s.Attribute("ValueName"))));
            AddSection("SupplementalPolicySigners", Entries("SupplementalPolicySigners").DistinctBy(SignerId));
            AddSection("Macros", Entries("Macros").GroupBy(m => (string)m.Attribute("Id"))
                .Select(g => g.DistinctBy(m => (string)m.Attribute("Value")).Single()));
            AddSection("AppSettings", Entries("AppSettings").DistinctBy(e => e.ToString()));
            return result;

            // Update and supplemental signer lists use the remapped signer ID as their key.
            static string SignerId(XElement reference) => reference.Attribute("SignerId").Value;

            // Omit optional sections when no input contributed entries.
            void AddSection(string name, IEnumerable<XElement> items)
            {
                var section = new XElement(NS + name, items);
                if (section.HasElements)
                {
                    result.Add(section);
                }
            }
        }

        /// <summary>
        /// Reads one XML file and checks the policy root and required top-level elements.
        /// This is a structural check, not full schema validation.
        /// </summary>
        /// <param name="path">Path to the source XML policy.</param>
        /// <returns>The policy root whose references will be updated in memory.</returns>
        private static XElement Load(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(stream);
            var root = XElement.Load(reader);
            if (root.Name != NS + "SiPolicy" || root.Element(NS + "VersionEx") == null ||
                root.Element(NS + "PlatformID") == null || root.Element(NS + "Rules") == null)
            {
                throw new InvalidDataException($"Not a valid App Control policy: {path}");
            }
            return root;
        }

        /// <summary>
        /// Tracks the merged definitions for one section across all input policies.
        /// Equivalent definitions can share an output ID only in compatible scopes.
        /// </summary>
        /// <param name="section">The EKUs, FileRules, or Signers section.</param>
        private sealed class Definitions(string section)
        {
            private readonly Dictionary<(string Definition, string Scope), XElement> byScope = new();
            public List<XElement> Values { get; } = new();

            /// <summary>
            /// Resolves input IDs against their source policy, adds or reuses definitions,
            /// and rewrites the supplied references in place to point to the merged IDs.
            /// </summary>
            /// <param name="policy">Source policy containing the referenced definitions.</param>
            /// <param name="index">Zero-based input position used to distinguish IDs from different files.</param>
            /// <param name="references">Attributes that refer to definitions in this section.</param>
            /// <exception cref="InvalidDataException">A reference has no definition in its source policy.</exception>
            public void Remap(XElement policy, int index, IEnumerable<XAttribute> references)
            {
                var definitions = policy.Elements(NS + section).Elements().ToDictionary(e => e.Attribute("ID").Value);
                foreach (var group in references.GroupBy(a => a.Value))
                {
                    if (!definitions.TryGetValue(group.Key, out var definition))
                    {
                        throw new InvalidDataException($"Missing {section} definition: {group.Key}");
                    }

                    var identity = new XElement(definition.Name, definition.Attributes()
                        .Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName is not ("ID" or "FriendlyName" or "Name"))
                        .OrderBy(a => a.Name.LocalName, StringComparer.Ordinal),
                        definition.Elements().Where(e => e.Name != NS + "FileAttribRef"));
                    var attributes = definition.Elements(NS + "FileAttribRef");
                    bool fileScoped = attributes.Any();
                    identity.SetAttributeValue("FileScoped", fileScoped);
                    // Combining publisher file lists is safe only if every use has
                    // the same scenario, allow/deny role and exceptions.
                    string sharedScope = fileScoped ? string.Concat(group.Select(Scope).Order(StringComparer.Ordinal)) : null;
                    string key = identity.ToString(SaveOptions.DisableFormatting);
                    XElement added = null;
                    foreach (var uses in group.GroupBy(a => sharedScope ?? Scope(a)))
                    {
                        // ConfigCI seeds the output with the first input as-is, then
                        // coalesces equivalent definitions as later inputs are added.
                        if (index == 0 || !byScope.TryGetValue((key, uses.Key), out var target))
                        {
                            if (added == null)
                            {
                                added = new XElement(definition);
                                added.SetAttributeValue("ID", $"{group.Key}_{index}");
                                Values.Add(added);
                            }
                            target = added;
                            byScope.TryAdd((key, uses.Key), target);
                        }
                        else if (fileScoped)
                        {
                            var existing = target.Elements(NS + "FileAttribRef").Attributes("RuleID").Select(a => a.Value).ToHashSet();
                            target.Add(attributes.Where(r => existing.Add(r.Attribute("RuleID").Value)));
                        }

                        foreach (var reference in uses)
                        {
                            reference.Value = target.Attribute("ID").Value;
                        }
                    }
                }
            }

            /// <summary>
            /// Builds a comparison key from the reference's role, signer group, scenario,
            /// and exceptions so merging cannot transfer permissions between uses.
            /// </summary>
            /// <param name="reference">The ID attribute at the point of use.</param>
            /// <returns>A scope key independent of the source ID.</returns>
            private static string Scope(XAttribute reference)
            {
                var use = reference.Parent;
                return new XElement(use.Name, use.Ancestors(NS + "SigningScenario").Attributes("Value"),
                    new XAttribute("Group", use.Parent.Parent.Name.LocalName), use.Elements())
                    .ToString(SaveOptions.DisableFormatting);
            }
        }

        /// <summary>
        /// Groups scenarios by numeric value, translates inherited IDs to the selected
        /// output IDs, and combines references separately for each signer group and role.
        /// </summary>
        /// <param name="inputs">Scenarios in policy order with rule and signer IDs already remapped.</param>
        /// <returns>The SigningScenarios section, including the kernel and user scenarios.</returns>
        private static XElement MergeScenarios(XElement[] inputs)
        {
            var output = new XElement(NS + "SigningScenarios");
            var defaults = new[] { EmptyScenario(131, "DRIVERS_1"), EmptyScenario(12, "WINDOWS") };
            var groups = inputs.Concat(defaults).GroupBy(s => (int)s.Attribute("Value")).ToArray();
            var ids = groups.ToDictionary(g => g.Key, g => g.First().Attribute("ID").Value);
            if (ids.Values.Distinct().Count() != ids.Count)
            {
                throw new InvalidDataException("A signing scenario ID has conflicting values.");
            }

            foreach (var group in groups)
            {
                var scenario = new XElement(NS + "SigningScenario", group.First().Attributes());
                var inherited = group.SelectMany(s => ((string)s.Attribute("InheritedScenarios") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(id => ids[(int)s.Parent.Elements().Single(e => (string)e.Attribute("ID") == id).Attribute("Value")]))
                    .Distinct().ToArray();
                if (inherited.Length > 0)
                {
                    scenario.SetAttributeValue("InheritedScenarios", string.Join(",", inherited));
                }

                foreach (var name in new[] { "ProductSigners", "TestSigners", "TestSigningSigners" })
                {
                    var sources = group.Elements(NS + name).ToArray();
                    if (sources.Length == 0)
                    {
                        continue;
                    }
                    var signers = new XElement(NS + name);
                    foreach (var kind in new[] { "AllowedSigners", "DeniedSigners", "FileRulesRef" })
                    {
                        var lists = sources.Elements(NS + kind);
                        if (lists.Any())
                        {
                            signers.Add(new XElement(NS + kind, lists.First().Attributes(),
                                lists.Elements().DistinctBy(e => (string)e.Attribute("SignerId") ?? (string)e.Attribute("RuleID"))));
                        }
                    }
                    scenario.Add(signers);
                }

                var tags = group.Elements(NS + "AppIDTags");
                if (tags.Any())
                {
                    scenario.Add(new XElement(NS + "AppIDTags", tags.First().Attributes(),
                        tags.Elements().DistinctBy(t => (string)t.Attribute("Key"))));
                }
                output.Add(scenario);
            }
            return output;

            // Match ConfigCI's default scenario structure when an input omits kernel or user mode.
            static XElement EmptyScenario(int value, string id) => new XElement(NS + "SigningScenario",
                new XAttribute("Value", value), new XAttribute("ID", $"ID_SIGNINGSCENARIO_{id}"),
                new XElement(NS + "ProductSigners"));
        }
    }
}
