// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using Xunit;

namespace WDAC_Wizard.Tests
{
    [Collection("BinaryPolicyConverter")]
    public class PSCmdletsTests
    {
        /// <summary>Verifies that only modules with a private CodeIntegrity assembly need a separate process.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ConfigCI_IsolatesModulesThatShipTheirOwnCodeIntegrityAssembly(bool hasPrivateAssembly)
        {
            var directory = Directory.CreateTempSubdirectory("WizardConfigCI_");
            string manifest = Path.Combine(directory.FullName, "ConfigCI.psd1");
            string dll = Path.Combine(directory.FullName, "Microsoft.Security.CodeIntegrity.dll");
            try
            {
                File.WriteAllText(manifest, "@{ ModuleVersion='1.0' }");
                if (hasPrivateAssembly)
                {
                    // Simulate the inbox layout without copying or loading a second binary.
                    File.WriteAllBytes(dll, Array.Empty<byte>());
                }

                string check = hasPrivateAssembly
                    ? $"if ($PID -eq {Environment.ProcessId} -or $PSEdition -ne 'Desktop') {{ throw 'ConfigCI was not isolated' }}"
                    : $"if ($PID -ne {Environment.ProcessId}) {{ throw 'Unexpected process for legacy ConfigCI' }}";
                PSCmdlets.InvokeConfigCI("if (!(Get-Module ConfigCI)) { throw 'ConfigCI was not imported' }; " + check, directory.FullName);
            }
            finally
            {
                File.Delete(dll);
                File.Delete(manifest);
                directory.Delete();
            }
        }

        /// <summary>Reproduces the assembly load order that previously prevented ConfigCI from running in the Wizard.</summary>
        [Fact]
        public void ConfigCI_CompilesPolicyWithWizardAssemblyLoaded()
        {
            string xml = Path.Combine(AppContext.BaseDirectory, "res", "WindowsWorks2026-05-22.xml");
            string binary = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.cip");
            try
            {
                System.Reflection.Assembly.Load("Microsoft.Security.CodeIntegrity");
                PSCmdlets.InvokeConfigCI($"ConvertFrom-CIPolicy -XmlFilePath \"{xml}\" -BinaryFilePath \"{binary}\" -ErrorAction Stop");
                Assert.NotNull(Microsoft.Security.CodeIntegrity.Policy.ParseToSiPolicy(File.ReadAllBytes(binary)));
            }
            finally
            {
                File.Delete(binary);
            }
        }
    }
}
