// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System;
using System.IO;

namespace WDAC_Wizard
{
    /// <summary>
    /// Converts between binary App Control policy files (.cip/.p7b) and XML
    /// using the Microsoft.Security.CodeIntegrity NuGet package.
    /// </summary>
    internal static class BinaryPolicyConverter
    {
        /// <summary>
        /// Compiles an XML policy beside its source as SiPolicy.p7b for legacy policies
        /// or as a .cip file named after the policy ID for multi-policy deployments.
        /// </summary>
        /// <param name="xmlPath">Path to the App Control policy XML file.</param>
        /// <returns>The binary file path, or an empty string if compilation or writing fails.</returns>
        internal static string CompilePolicyBinary(string xmlPath)
        {
            try
            {
                var policy = Helper.DeserializeXMLtoPolicy(xmlPath);
                if (policy == null)
                {
                    return string.Empty;
                }

                if (policy.BasePolicyID != null && !Guid.TryParseExact(policy.PolicyID, "B", out _))
                {
                    throw new InvalidDataException("A multi-policy file requires a valid PolicyID.");
                }

                string fileName = policy.BasePolicyID == null ? "SiPolicy.p7b" : $"{policy.PolicyID}.cip";
                string output = Path.Combine(Path.GetDirectoryName(xmlPath), fileName);
                Logger.Log.AddInfoMsg($"Compiling policy: {xmlPath} to {output}");

                // Compile before opening the destination so a rejected policy cannot truncate it.
                using var input = File.OpenRead(xmlPath);
                using var binary = new MemoryStream();
                Microsoft.Security.CodeIntegrity.Policy.ConvertFromCodeIntegrityPolicy(input, binary);
                using var destination = File.Create(output);
                binary.WriteTo(destination);
                return output;
            }
            catch (Exception ex)
            {
                Logger.Log.AddErrorMsg("BinaryPolicyConverter: Compilation failed", ex);
                return string.Empty;
            }
        }

        /// <summary>
        /// Converts a binary policy file (.cip/.p7b) to XML using ParseToSiPolicy,
        /// then serializes the resulting SiPolicy object to an XML file on disk.
        /// </summary>
        /// <param name="binaryPolicyPath">Path to the .cip or .p7b file</param>
        /// <returns>Path to the converted XML file, or empty string on failure</returns>
        public static string ConvertToXml(string binaryPolicyPath)
        {
            if (string.IsNullOrEmpty(binaryPolicyPath) || !File.Exists(binaryPolicyPath))
            {
                Logger.Log.AddErrorMsg("BinaryPolicyConverter: Invalid or missing binary policy path: " + binaryPolicyPath);
                return string.Empty;
            }

            string xmlOutputPath = GetOutputXmlPath(binaryPolicyPath);

            try
            {
                Logger.Log.AddInfoMsg("BinaryPolicyConverter: Parsing binary policy: " + binaryPolicyPath);
                byte[] binaryData = File.ReadAllBytes(binaryPolicyPath);

                // ParseToSiPolicy returns Microsoft.Security.CodeIntegrity.SiPolicy which is a
                // different type from the Wizard's SiPolicy. Serialize it to XML on disk, then
                // let the Wizard deserialize it with its own type via Helper.DeserializeXMLtoPolicy.
                var ciSiPolicy = Microsoft.Security.CodeIntegrity.Policy.ParseToSiPolicy(binaryData);

                if (ciSiPolicy == null)
                {
                    Logger.Log.AddErrorMsg("BinaryPolicyConverter: ParseToSiPolicy returned null.");
                    return string.Empty;
                }

                // Serialize the CodeIntegrity SiPolicy to XML using its own type's serializer,
                // since it's a different type from the Wizard's SiPolicy
                var serializer = new System.Xml.Serialization.XmlSerializer(ciSiPolicy.GetType());
                using (var writer = new StreamWriter(xmlOutputPath))
                {
                    serializer.Serialize(writer, ciSiPolicy);
                }

                if (File.Exists(xmlOutputPath))
                {
                    Logger.Log.AddInfoMsg("BinaryPolicyConverter: Successfully converted to: " + xmlOutputPath);
                    return xmlOutputPath;
                }

                Logger.Log.AddErrorMsg("BinaryPolicyConverter: Output XML file was not created.");
                return string.Empty;
            }
            catch (Exception ex)
            {
                Logger.Log.AddErrorMsg("BinaryPolicyConverter: Conversion failed: " + ex.ToString());
                return string.Empty;
            }
        }

        /// <summary>
        /// Generates the output XML path for a binary policy file.
        /// Attempts to write to the same directory as the binary file.
        /// Falls back to the user's Documents folder if write access is denied.
        /// </summary>
        private static string GetOutputXmlPath(string binaryPolicyPath)
        {
            string baseName = Path.GetFileNameWithoutExtension(binaryPolicyPath);
            string sourceDir = Path.GetDirectoryName(binaryPolicyPath);
            string xmlFileName = baseName + "_converted.xml";

            // Try writing to the source directory
            string outputPath = Path.Combine(sourceDir, xmlFileName);
            try
            {
                // Test write access by creating and immediately deleting a temp file
                string testFile = Path.Combine(sourceDir, Path.GetRandomFileName());
                using (File.Create(testFile)) { }
                File.Delete(testFile);

                return outputPath;
            }
            catch (UnauthorizedAccessException)
            {
                Logger.Log.AddInfoMsg("BinaryPolicyConverter: Write access denied to " + sourceDir + ". Falling back to Documents folder.");
            }
            catch (IOException)
            {
                Logger.Log.AddInfoMsg("BinaryPolicyConverter: Cannot write to " + sourceDir + ". Falling back to Documents folder.");
            }

            // Fall back to Documents folder
            string docsDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            outputPath = Path.Combine(docsDir, xmlFileName);
            Logger.Log.AddInfoMsg("BinaryPolicyConverter: Writing converted XML to: " + outputPath);
            return outputPath;
        }
    }
}
