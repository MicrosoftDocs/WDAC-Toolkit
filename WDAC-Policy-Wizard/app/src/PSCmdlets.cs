using System;
using System.IO;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Diagnostics;
using System.Security.Policy;
using Markdig.Helpers;
using System.Linq;

namespace WDAC_Wizard
{
    internal static class PSCmdlets
    {
        // Key already added PowerShell error HResult
        const int PSKEY_HRESULT = -2146233087;

        // Name of PS Script to generate signer policy (workaround for New-CIPolicyRule bug)
        const string PS_POLICYRULE_FILENAME = "CreateSignerPolicy.ps1";

        // Name of PS Script to generate signer policy (workaround for New-CIPolicy -ScanPath bug)
        const string PS_SCAN_FILENAME = "CreateScannedPolicy.ps1";

        /// <summary>
        /// Runs a ConfigCI command in a fresh runspace. Modules that ship their own
        /// CodeIntegrity assembly run in a separate Windows PowerShell 5.1 process.
        /// </summary>
        /// <param name="command">PowerShell script to run after importing ConfigCI.</param>
        /// <param name="moduleDirectory">Directory containing ConfigCI.psd1, or null to use the inbox module.</param>
        internal static void InvokeConfigCI(string command, string moduleDirectory = null)
        {
            // Newer inbox modules load a .NET Framework build of the Wizard's .NET 8
            // CodeIntegrity assembly. Even matching versions collide in the same process.
            moduleDirectory ??= Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules\ConfigCI");
            using var process = File.Exists(Path.Combine(moduleDirectory, "Microsoft.Security.CodeIntegrity.dll"))
                ? new PowerShellProcessInstance(new Version(5, 1), null, null, false)
                : null;
            using Runspace runspace = process == null
                ? RunspaceFactory.CreateRunspace()
                : RunspaceFactory.CreateOutOfProcessRunspace(null, process);
            runspace.Open();
            using Pipeline pipeline = runspace.CreatePipeline();
            var import = new Command("Import-Module");
            import.Parameters.Add("Name", Path.Combine(moduleDirectory, "ConfigCI.psd1"));
            import.Parameters.Add("ErrorAction", "Stop");
            if (process == null)
            {
                import.Parameters.Add("SkipEditionCheck");
            }
            pipeline.Commands.Add(import);
            pipeline.Commands.AddScript(command);
            pipeline.Invoke();
        }

        /// <summary>
        /// Creates a WDAC policy for a signer rule to be used in signer rules
        /// </summary>
        /// <param name="customRule"></param>
        /// <param name="policyPath"></param>
        /// <returns></returns>
        internal static SiPolicy CreatePolicyRuleFromPS(PolicyCustomRules customRule, string policyPath=null)
        {
            // As a result of a bug in the ConfigCI New-CiPolicyRule variable output, the New-CIPolicyRule command
            // must be run in Powershell.exe (5.x) as opposed to PowerShell Core (7.x). Once the deserialization bug is 
            // fixed, the PS commands can be run in the runspace like all other commands
            
            // Scan the file to extract the TBS hash (or hashes for fallback) and, optionally, the CN for the signer rules
            string level = string.Empty;
            string deny = "False";
            string ps1File = Path.Combine(Helper.GetExecutablePath(false), PS_POLICYRULE_FILENAME);
            string wizardPath = Helper.GetExecutablePath(true);

            // Set Rule Level
            if(customRule.Type == PolicyCustomRules.RuleType.Hash)
            {
                level = "Hash";
            }
            else
            {
                if (customRule.CheckboxCheckStates.checkBox1) // Publisher checkbox selected
                {
                    level = "Publisher";
                }
                else // Publisher checkbox unselected - create a PCA rule
                {
                    level = "PcaCertificate";
                }
            }

            // Set temp filepath if null
            if(policyPath == null)
            {
                policyPath = Path.Combine(Helper.GetTempFolderPathRoot(), "DummyHashPolicy.xml");
            }

            if (customRule.Permission == PolicyCustomRules.RulePermission.Deny)
            {
                deny = "True";
            }

            string newPolicyScriptCmd = $"-NoProfile -ExecutionPolicy Bypass -File \"{ps1File}\" -WdacBinPath \"{wizardPath}\" " +
                $"-DriverFilePath \"{customRule.ReferenceFile}\" -PolicyPath \"{policyPath}\" -Level {level} -Deny {deny}";

            Logger.Log.AddInfoMsg($"Running the following PS cmd in CreateSignerPolicyFromPS(): {newPolicyScriptCmd}");

            // Execute the Powershell (5.x) via Start Process
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = newPolicyScriptCmd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            Process process = new Process
            {
                StartInfo = startInfo
            };

            try
            {
                process.Start();
                process.WaitForExit();

                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();

                if(!string.IsNullOrEmpty(error))
                {
                    Logger.Log.AddErrorMsg($"CreatePolicyRuleFromPS() threw the following error: {error}");
                }
                
            }
            catch (Exception e)
            {
                Logger.Log.AddErrorMsg("CreatePolicyRuleFromPS() caught the following exception", e);
                return null;
            }

            // Remap the signer, file attribute and hash rule IDs to guarantee uniqueness
            // De-serialize the dummy policy to get the signer or file rule objects
            return PolicyHelper.RemapIDs(Helper.DeserializeXMLtoPolicy(policyPath), customRule.Type);
        }

        /// <summary>
        /// Tries to add attributes like filename, publisher and version to non-custom publisher rules
        /// </summary>
        /// <param name="customRule"></param>
        /// <param name="policyPath"></param>
        /// <param name="basePolicyToSupplementPath">Path to the base policy that the supplemental policy extends</param>
        /// <returns></returns>
        internal static SiPolicy CreateScannedPolicyFromPS(PolicyCustomRules customRule, string policyPath, string basePolicyToSupplementPath = null)
        {
            // As a result of a bug in the ConfigCI New-CIPolicy -ScanPath in PWSH Core, the scan command
            // must be run in Powershell.exe (5.x) 

            string scanPath = customRule.ReferenceFile; 
            string level = customRule.Scan.Levels[0];
            string fallbacks = "Hash";
            string pathsToOmit = "";
            string deny = "False";
            string userPEs = "False";
            string ps1File = Path.Combine(Helper.GetExecutablePath(false), PS_SCAN_FILENAME);
            string wizardPath = Helper.GetExecutablePath(true);

            // Add fallback levels, if applicable
            if (customRule.Scan.Levels.Count > 1)
            {
                // Always ensure Hash is the final fallback for unsigned files.
                // Remove any existing Hash entry and append it at the end.
                var fallbackList = customRule.Scan.Levels.Skip(1)
                    .Where(l => !l.Equals("Hash", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                fallbackList.Add("Hash");
                fallbacks = string.Join(",", fallbackList);
            }

            // Add paths to omit, if applicable
            if (customRule.Scan.OmitPaths.Count > 0)
            {
                pathsToOmit = string.Join(",", customRule.Scan.OmitPaths);
            }

            // Handle User mode PEs, if applicable
            if (customRule.SigningScenarioCheckStates.umciEnabled)
            {
                userPEs = "True";
            }

            // Allow vs Deny rule case
            if (customRule.Permission == PolicyCustomRules.RulePermission.Deny)
            {
                deny = "True";
            }

            string newPolicyScriptCmd = $"-NoProfile -NoLogo -NonInteractive -ExecutionPolicy Bypass -File \"{ps1File}\" -ScanPath \"{scanPath}\" " +
                $"-PolicyPath \"{policyPath}\" -Level {level} -Fallback {fallbacks} -PathsToOmit \"{pathsToOmit}\"" +
                $" -Deny {deny} -UserPEs {userPEs}";

            Logger.Log.AddInfoMsg($"Running the following PS cmd in CreateScannedPolicyFromPS(): {newPolicyScriptCmd}");

            // Execute the Powershell (5.x) via Start Process
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = newPolicyScriptCmd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            Process process = new Process
            {
                StartInfo = startInfo
            };

            try
            {
                process.Start();
                // Read streams asynchronously to avoid deadlocks and allow PS to flush output
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit();

                if (!string.IsNullOrEmpty(error))
                {
                    Logger.Log.AddErrorMsg($"CreateScannedPolicyFromPS() threw the following error: {error}");
                }

            }
            catch (Exception e)
            {
                Logger.Log.AddErrorMsg("CreateScannedPolicyFromPS() caught the following exception", e);
                return null;
            }

            // De-serialize the dummy policy to get the signer objects
            SiPolicy siPolicy = Helper.DeserializeXMLtoPolicy(policyPath);

            // Remove all the default policy rules
            // Do not set to null which causes invalid file at compilation time - Issue #218
            if (siPolicy != null)
            {
                siPolicy.Rules = new RuleType[1];
            }
            return siPolicy;
        }

        /// <summary>
        /// Runs Add-SignerRule against a temporary policy and remaps the generated IDs
        /// so the signer can be merged into the destination policy.
        /// </summary>
        /// <param name="customRule">Certificate, signing scenarios, and allow or deny action.</param>
        /// <param name="policyPath">Path to the temporary XML policy that ConfigCI modifies.</param>
        /// <returns>The policy containing the remapped signer rules.</returns>
        internal static SiPolicy AddSignerRuleFromPS(PolicyCustomRules customRule, string policyPath)
        {
            string addSignerCmd = $"Add-SignerRule -CertificatePath \"{customRule.ReferenceFile}\" -FilePath \"{policyPath}\"";

            // Add -User if user mode
            if (customRule.SigningScenarioCheckStates.umciEnabled)
            {
                addSignerCmd += " -User";
            }

            // Add -Kernel if kernel mode
            if (customRule.SigningScenarioCheckStates.kmciEnabled)
            {
                addSignerCmd += " -Kernel";
            }

            // Append -Deny for deny rules
            if (customRule.Permission == PolicyCustomRules.RulePermission.Deny)
            {
                addSignerCmd += " -Deny";
            }

            Logger.Log.AddInfoMsg($"Running the following PS command: {addSignerCmd}");

            try
            {
                InvokeConfigCI(addSignerCmd);
            }
            catch (Exception e)
            {
                Logger.Log.AddErrorMsg($"Exception encountered in AddSignerRuleFromPS(): {e}");
            }

            // De-serialize the dummy policy to get the signer objects
            SiPolicy siPolicy = Helper.DeserializeXMLtoPolicy(policyPath);

            // Remove all the default policy rules
            // Do not set to null which causes invalid file at compilation time - Issue #218
            if (siPolicy != null)
            {
                siPolicy.Rules = new RuleType[1];
            }

            return PolicyHelper.RemapIDs(siPolicy, customRule.Type);
        }

        /// <summary>
        /// Imports the scan script's signing certificate into the current user's
        /// Trusted Publishers store to avoid publisher prompts during scripted operations.
        /// </summary>
        /// <returns>True if the certificate pipeline completed without throwing an exception.</returns>
        internal static bool AddPSSigner()
        {
            try
            {
                // Certificate commands don't need the ConfigCI import used by policy pipelines.
                using Runspace runspace = RunspaceFactory.CreateRunspace();
                runspace.Open();
                using Pipeline pipeline = runspace.CreatePipeline();

                string ps1File = Path.Combine(Helper.GetExecutablePath(false), PS_SCAN_FILENAME);
                string tempPath = Path.GetTempFileName();
                pipeline.Commands.AddScript($"$certificate = Get-AuthenticodeSignature -FilePath \"{ps1File}\" | Select-Object -ExpandProperty SignerCertificate");
                pipeline.Commands.AddScript($"Export-Certificate -Cert $certificate -FilePath \"{tempPath}\"");
                pipeline.Commands.AddScript($"Import-Certificate -FilePath \"{tempPath}\" -CertStoreLocation Cert:\\CurrentUser\\TrustedPublisher");

                foreach (var cmd in pipeline.Commands)
                {
                    Logger.Log.AddInfoMsg($"Running PS Cmd: {cmd}");
                }

                pipeline.Invoke();
                return true;
            }
            catch (Exception e)
            {
                Logger.Log.AddErrorMsg($"Exception encountered in {nameof(AddPSSigner)}()", e);
                return false;
            }
        }
    }
}
