using System.Text;
using System.Text.RegularExpressions;

namespace WorkFunny.Engine.Tools;

public sealed record AnalyzedCommandStatement(
    string RawText,
    string OriginalCommand,
    string NormalizedCommand,
    IReadOnlyList<string> Arguments,
    IReadOnlyList<string> RedirectWritePaths,
    bool HasDynamicInvocation,
    bool HasObfuscation,
    bool HasNetworkCapability,
    bool IsDestructive,
    int Depth);

public sealed record CommandAnalysisResult(
    string OriginalCommand,
    IReadOnlyList<AnalyzedCommandStatement> Statements,
    IReadOnlyList<string> NormalizedCommands,
    IReadOnlyList<string> RedirectWritePaths,
    bool HasDynamicInvocation,
    bool HasObfuscation,
    bool HasInvalidEncoding,
    bool IsFailClosed,
    bool HasNetworkCapability,
    bool IsDestructive,
    bool RequiresConfirmation,
    string RiskLevel,
    IReadOnlyList<string> Findings)
{
    public bool IsReadOnlySafe =>
        !RequiresConfirmation &&
        !HasDynamicInvocation &&
        !HasObfuscation &&
        !HasInvalidEncoding &&
        !IsFailClosed &&
        !HasNetworkCapability &&
        !IsDestructive &&
        RedirectWritePaths.Count == 0;
}

/// <summary>
/// Zero-heavy-dependency Fail-Closed PowerShell Lexer/AST analyzer.
/// Strips backtick obfuscation (outside single-quoted strings), normalizes aliases/module prefixes,
/// splits compound/nested statements, penetrates cmd /c & powershell -Command/-EncodedCommand recursively,
/// flags dynamic invocation, extracts redirection write targets, and classifies network/destructive capabilities.
/// </summary>
public sealed partial class PowerShellCommandAnalyzer
{
    public const int MaxRecursionDepth = 8;

    private static readonly Dictionary<string, string> CommandAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ri"] = "Remove-Item",
        ["rm"] = "Remove-Item",
        ["del"] = "Remove-Item",
        ["erase"] = "Remove-Item",
        ["rd"] = "Remove-Item",
        ["rmdir"] = "Remove-Item",
        ["iwr"] = "Invoke-WebRequest",
        ["curl"] = "Invoke-WebRequest",
        ["wget"] = "Invoke-WebRequest",
        ["irm"] = "Invoke-RestMethod",
        ["iex"] = "Invoke-Expression",
        ["cat"] = "Get-Content",
        ["type"] = "Get-Content",
        ["gc"] = "Get-Content",
        ["sc"] = "Set-Content",
        ["ac"] = "Add-Content",
        ["cp"] = "Copy-Item",
        ["copy"] = "Copy-Item",
        ["mv"] = "Move-Item",
        ["move"] = "Move-Item",
        ["ls"] = "Get-ChildItem",
        ["dir"] = "Get-ChildItem",
        ["gci"] = "Get-ChildItem",
        ["ni"] = "New-Item",
        ["mkdir"] = "New-Item",
        ["md"] = "New-Item",
        ["ren"] = "Rename-Item",
        ["rni"] = "Rename-Item",
        ["kill"] = "Stop-Process",
        ["spps"] = "Stop-Process",
        ["ps"] = "Get-Process",
        ["gps"] = "Get-Process",
        ["sl"] = "Set-Location",
        ["cd"] = "Set-Location",
        ["chdir"] = "Set-Location",
        ["pwd"] = "Get-Location",
        ["gl"] = "Get-Location",
        ["echo"] = "Write-Output",
        ["write"] = "Write-Output",
        ["tee"] = "Tee-Object",
        ["cls"] = "Clear-Host",
        ["clear"] = "Clear-Host",
        ["select"] = "Select-Object",
        ["where"] = "Where-Object",
        ["foreach"] = "ForEach-Object",
        ["icm"] = "Invoke-Command",
        ["saps"] = "Start-Process",
        ["start"] = "Start-Process"
    };

    private static readonly HashSet<string> NetworkCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Invoke-WebRequest",
        "Invoke-RestMethod",
        "Start-BitsTransfer",
        "curl",
        "curl.exe",
        "wget",
        "wget.exe",
        "ssh",
        "ssh.exe",
        "scp",
        "scp.exe",
        "sftp",
        "sftp.exe",
        "ftp",
        "ftp.exe",
        "tftp",
        "tftp.exe",
        "telnet",
        "telnet.exe",
        "nc",
        "ncat",
        "netcat",
        "socat",
        "Test-NetConnection",
        "tnc",
        "Resolve-DnsName",
        "nslookup",
        "nslookup.exe",
        "bitsadmin",
        "bitsadmin.exe",
        "certutil",
        "certutil.exe",
        "Send-MailMessage",
        "winget",
        "choco",
        "scoop",
        "nuget",
        "pip",
        "pip3",
        "npm",
        "yarn",
        "pnpm",
        "gh",
        "az",
        "aws",
        "kubectl"
    };

    private static readonly HashSet<string> DestructiveCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Remove-Item",
        "Remove-ItemProperty",
        "Format-Volume",
        "Format-Disk",
        "Clear-Disk",
        "Clear-Content",
        "Clear-Item",
        "Clear-ItemProperty",
        "Stop-Process",
        "Stop-Computer",
        "Restart-Computer",
        "diskpart",
        "diskpart.exe",
        "shutdown",
        "shutdown.exe",
        "mkfs",
        "dd",
        "taskkill",
        "taskkill.exe",
        "takeown",
        "takeown.exe",
        "icacls",
        "icacls.exe",
        "bcdedit",
        "Set-ExecutionPolicy",
        "cipher",
        "rm",
        "del",
        "rmdir"
    };

    private static readonly HashSet<string> DynamicCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "Invoke-Expression",
        "Invoke-Command",
        "Add-Type"
    };

    private static readonly string[] NetworkTypeOrMethodMarkers =
    [
        "Net.WebClient",
        "System.Net.WebClient",
        "HttpClient",
        "System.Net.Http",
        "WebRequest",
        "HttpWebRequest",
        "TcpClient",
        "UdpClient",
        "Sockets.Socket",
        "Net.Dns",
        "System.Net.Dns",
        "MSXML2.XMLHTTP",
        "MSXML2.ServerXMLHTTP",
        "WinHttp.WinHttpRequest",
        "Start-BitsTransfer",
        "DownloadString",
        "DownloadFile",
        "DownloadData",
        "UploadString",
        "UploadFile",
        "UploadData",
        "Invoke-WebRequest",
        "Invoke-RestMethod"
    ];

    public CommandAnalysisResult Analyze(string? command)
    {
        var input = command ?? string.Empty;
        var ctx = new AnalysisAccumulator(input);

        if (string.IsNullOrWhiteSpace(input))
        {
            return ctx.Build();
        }

        AnalyzeScriptRecursive(input, depth: 0, ctx);
        return ctx.Build();
    }

    private void AnalyzeScriptRecursive(string script, int depth, AnalysisAccumulator acc)
    {
        if (depth > MaxRecursionDepth)
        {
            acc.MarkFailClosed($"Exceeded maximum recursive command analysis depth ({MaxRecursionDepth}).");
            return;
        }

        var lexResult = LexPowerShell(script);
        if (lexResult.HasParseError)
        {
            acc.MarkFailClosed(lexResult.ParseError ?? "Failed to parse command safely (unbalanced quotes or brackets).");
        }

        if (lexResult.HasBacktickObfuscation)
        {
            acc.HasObfuscation = true;
            acc.AddFinding("Detected PowerShell backtick obfuscation outside single-quoted string literals.");
        }

        // Scan raw text (and backtick-stripped text) for static .NET network/file calls, [scriptblock]::Create(...), and reflection ::('...')
        var deobfuscatedScanText = StripBackticksForStaticScan(script);
        foreach (var scanTarget in new[] { script, deobfuscatedScanText })
        {
            if (ScriptBlockCreateRegex().IsMatch(scanTarget))
            {
                acc.HasDynamicInvocation = true;
                acc.AddFinding("Detected [scriptblock]::Create(...) dynamic code construction.");
            }

            if (ReflectionInvokeRegex().IsMatch(scanTarget))
            {
                acc.HasDynamicInvocation = true;
                acc.AddFinding("Detected dynamic reflection member invocation '::(...)'.");
            }

            foreach (var marker in NetworkTypeOrMethodMarkers)
            {
                if (scanTarget.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    acc.HasNetworkCapability = true;
                    acc.AddFinding($"Detected network API/cmdlet reference '{marker}'.");
                }
            }

            AuditIoFileStaticCalls(scanTarget, acc);
        }

        foreach (var nestedScript in lexResult.NestedScripts)
        {
            AnalyzeScriptRecursive(nestedScript, depth + 1, acc);
        }

        var statements = SplitIntoStatements(lexResult.Tokens);
        foreach (var stmtTokens in statements)
        {
            if (stmtTokens.Count == 0)
            {
                continue;
            }

            AnalyzeStatementTokens(stmtTokens, depth, acc);
        }
    }

    private void AnalyzeStatementTokens(List<PsToken> tokens, int depth, AnalysisAccumulator acc)
    {
        var idx = 0;
        var hasCallOperator = false;

        if (tokens[0].Kind == PsTokenKind.Operator && tokens[0].Value is "&" or ".")
        {
            hasCallOperator = true;
            idx = 1;
            if (idx >= tokens.Count)
            {
                acc.HasDynamicInvocation = true;
                acc.AddFinding($"Dangling '{tokens[0].Value}' invocation operator.");
                return;
            }
        }

        var cmdToken = tokens[idx];
        var rawStatement = string.Join(" ", tokens.Select(t => t.RawValue));

        // Detect dynamic invocation: & $cmd, . $script, & (...), & { ... }, & "$cmd"
        if (hasCallOperator && IsDynamicTargetToken(cmdToken))
        {
            acc.HasDynamicInvocation = true;
            acc.AddFinding($"Blocked/flagged dynamic invocation via '{tokens[0].Value} {cmdToken.RawValue}'.");

            var stmtRedirects = ExtractRedirections(tokens, out var argTokens);
            foreach (var r in stmtRedirects)
            {
                AddRedirectTargetWithVariableGuard(r, acc);
            }

            acc.Statements.Add(new AnalyzedCommandStatement(
                rawStatement,
                cmdToken.Value,
                cmdToken.Value,
                argTokens.Select(a => a.Value).ToList(),
                stmtRedirects,
                HasDynamicInvocation: true,
                HasObfuscation: cmdToken.HadBacktickEscape,
                HasNetworkCapability: false,
                IsDestructive: false,
                depth));
            return;
        }

        var originalCmd = UnwrapCommandName(cmdToken);
        var normalizedCmd = NormalizeCommandName(originalCmd);
        var stmtObfuscated = cmdToken.HadBacktickEscape;

        // Also check if any token looks like variable invocation or scriptblock::Create
        if (originalCmd.StartsWith('$') || cmdToken.Kind == PsTokenKind.NestedBlock)
        {
            acc.HasDynamicInvocation = true;
            acc.AddFinding($"Detected dynamic command expression '{cmdToken.RawValue}'.");
        }

        var redirects = ExtractRedirections(tokens.Skip(idx + 1).ToList(), out var remainingArgs);

        // Check cmdlet write targets (Out-File, Set-Content, Add-Content, Export-Csv, Tee-Object, New-Item, Invoke-WebRequest -OutFile, Start-Process -RedirectStandardOutput)
        ExtractCmdletWriteTargets(normalizedCmd, remainingArgs, redirects);

        foreach (var path in redirects)
        {
            AddRedirectTargetWithVariableGuard(path, acc);
        }

        var argValues = remainingArgs.Select(a => a.Value).ToList();
        if (remainingArgs.Any(a => a.HadBacktickEscape))
        {
            stmtObfuscated = true;
            acc.HasObfuscation = true;
        }

        var isDynamic = hasCallOperator && IsDynamicTargetToken(cmdToken);
        if (DynamicCommands.Contains(normalizedCmd))
        {
            isDynamic = true;
            acc.HasDynamicInvocation = true;
            acc.AddFinding($"Detected dynamic execution command '{normalizedCmd}'.");

            // If Invoke-Expression has a literal string argument, also inspect it recursively.
            if (string.Equals(normalizedCmd, "Invoke-Expression", StringComparison.OrdinalIgnoreCase) &&
                remainingArgs.Count > 0 &&
                remainingArgs[0].Kind is PsTokenKind.SingleQuotedString or PsTokenKind.DoubleQuotedString &&
                !remainingArgs[0].Value.Contains('$'))
            {
                AnalyzeScriptRecursive(remainingArgs[0].Value, depth + 1, acc);
            }
        }

        var hasNetwork = IsNetworkStatement(normalizedCmd, argValues);
        if (hasNetwork)
        {
            acc.HasNetworkCapability = true;
            acc.AddFinding($"Command '{normalizedCmd}' has network capability.");
        }

        var isDestructive = IsDestructiveStatement(normalizedCmd, argValues);
        if (isDestructive)
        {
            acc.IsDestructive = true;
            acc.AddFinding($"Command '{normalizedCmd}' is potentially destructive.");
        }

        acc.AddNormalizedCommand(normalizedCmd);
        acc.Statements.Add(new AnalyzedCommandStatement(
            rawStatement,
            originalCmd,
            normalizedCmd,
            argValues,
            redirects,
            isDynamic,
            stmtObfuscated,
            hasNetwork,
            isDestructive,
            depth));

        // Penetrate cmd /c, powershell -Command / -EncodedCommand, bash -c
        TryPenetrateSubShell(normalizedCmd, remainingArgs, depth, acc);
    }

    private void TryPenetrateSubShell(
        string normalizedCmd,
        List<PsToken> args,
        int depth,
        AnalysisAccumulator acc)
    {
        var baseName = Path.GetFileNameWithoutExtension(normalizedCmd);
        if (string.Equals(baseName, "cmd", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < args.Count; i++)
            {
                var flag = args[i].Value;
                if (flag.StartsWith("/c", StringComparison.OrdinalIgnoreCase) ||
                    flag.StartsWith("/k", StringComparison.OrdinalIgnoreCase))
                {
                    var inlineTail = flag.Length > 2 ? flag[2..] : null;
                    string? innerRaw = null;
                    if (!string.IsNullOrWhiteSpace(inlineTail))
                    {
                        var rest = args.Skip(i + 1).Select(t => t.Value).Where(v => !string.IsNullOrEmpty(v)).ToList();
                        innerRaw = rest.Count > 0
                            ? $"{inlineTail} {string.Join(" ", rest)}"
                            : inlineTail;
                    }
                    else if (i + 1 < args.Count)
                    {
                        innerRaw = JoinArgValues(args, i + 1);
                    }

                    if (!string.IsNullOrWhiteSpace(innerRaw))
                    {
                        var stripped = StripCmdCaretEscapes(innerRaw, out var hadCaretObfuscation);
                        if (hadCaretObfuscation)
                        {
                            acc.HasObfuscation = true;
                            acc.AddFinding("Detected cmd.exe caret (^) obfuscation inside cmd /c.");
                        }

                        foreach (var cmdSegment in SplitCmdAmpersandChains(stripped))
                        {
                            AnalyzeScriptRecursive(cmdSegment, depth + 1, acc);
                        }
                    }
                    else
                    {
                        acc.MarkFailClosed("cmd /c missing target command payload.");
                    }

                    return;
                }
            }

            return;
        }

        if (baseName.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("pwsh", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < args.Count; i++)
            {
                var flag = args[i].Value;
                if (IsEncodedCommandFlag(flag, out var attachedEncoded))
                {
                    string? encoded = attachedEncoded;
                    if (string.IsNullOrWhiteSpace(encoded))
                    {
                        if (i + 1 >= args.Count)
                        {
                            acc.HasInvalidEncoding = true;
                            acc.MarkFailClosed("powershell -EncodedCommand missing Base64 payload.");
                            return;
                        }
                        encoded = args[i + 1].Value;
                    }

                    if (!TryDecodePowerShellBase64(encoded.Trim(), out var decodedScript, out var decodeError))
                    {
                        acc.HasInvalidEncoding = true;
                        acc.MarkFailClosed(decodeError ?? "Invalid Base64 in PowerShell -EncodedCommand.");
                        return;
                    }

                    acc.AddFinding("Decoded PowerShell -EncodedCommand Base64 payload for recursive audit.");
                    AnalyzeScriptRecursive(decodedScript, depth + 1, acc);
                    return;
                }

                if (IsCommandFlag(flag, out var attachedCmd))
                {
                    if (!string.IsNullOrWhiteSpace(attachedCmd))
                    {
                        var tail = JoinArgValues(args, i + 1);
                        var rest = !string.IsNullOrWhiteSpace(tail)
                            ? $"{attachedCmd} {tail}"
                            : attachedCmd;
                        AnalyzeScriptRecursive(rest, depth + 1, acc);
                    }
                    else if (i + 1 < args.Count)
                    {
                        var inner = JoinArgValues(args, i + 1);
                        if (string.IsNullOrWhiteSpace(inner))
                        {
                            acc.MarkFailClosed("powershell -Command missing command payload.");
                            return;
                        }
                        AnalyzeScriptRecursive(inner, depth + 1, acc);
                    }
                    else
                    {
                        acc.MarkFailClosed("powershell -Command missing command payload.");
                    }

                    return;
                }

                if (IsFileFlag(flag, out _))
                {
                    acc.MarkRequiresConfirmation("PowerShell -File executes an external script file.");
                    return;
                }

                if (IsPowerShellValueTakingSwitch(flag) && i + 1 < args.Count)
                {
                    i++;
                }
            }

            // Positional script block or command passed directly to powershell/pwsh (skipping value-taking switches)
            var posStart = FindFirstPowerShellPositionalArgIndex(args);
            if (posStart >= 0)
            {
                var positionalPayload = JoinArgValues(args, posStart);
                if (!string.IsNullOrWhiteSpace(positionalPayload))
                {
                    AnalyzeScriptRecursive(positionalPayload, depth + 1, acc);
                }
            }

            return;
        }

        if (baseName.Equals("bash", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("sh", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("zsh", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("dash", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("ksh", StringComparison.OrdinalIgnoreCase))
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (IsPosixShellCommandFlag(args[i].Value))
                {
                    if (i + 1 < args.Count)
                    {
                        var inner = args[i + 1].Value;
                        if (!string.IsNullOrWhiteSpace(inner))
                        {
                            AnalyzeScriptRecursive(inner, depth + 1, acc);
                        }
                    }
                    else
                    {
                        acc.MarkFailClosed($"{baseName} -c missing command payload.");
                    }
                    return;
                }
            }
            return;
        }

        if (baseName.Equals("wsl", StringComparison.OrdinalIgnoreCase))
        {
            var cmdStart = FindFirstWslCommandArgIndex(args);
            if (cmdStart >= 0)
            {
                var inner = JoinArgValues(args, cmdStart);
                if (!string.IsNullOrWhiteSpace(inner))
                {
                    AnalyzeScriptRecursive(inner, depth + 1, acc);
                }
            }
            return;
        }

        if (normalizedCmd.Equals("Start-Process", StringComparison.OrdinalIgnoreCase))
        {
            TryPenetrateStartProcess(args, depth, acc);
        }
    }

    private static string JoinArgValues(List<PsToken> args, int startIndex)
    {
        if (startIndex >= args.Count)
        {
            return string.Empty;
        }

        return string.Join(" ", args.Skip(startIndex).Select(t => t.Value).Where(v => !string.IsNullOrEmpty(v)));
    }

    private static bool IsPowerShellValueTakingSwitch(string token)
    {
        if (!TryExtractPowerShellFlagName(token, out var name, out var attachedValue) || attachedValue is not null)
        {
            return false;
        }

        return IsKnownPowerShellHostValueFlag(name);
    }

    private static bool IsKnownPowerShellHostValueFlag(string flagName)
    {
        if (flagName is "ep" or "w" or "if" or "of" or "config" or "wd" or "psf" or "v" or "ea")
        {
            return true;
        }

        return (flagName.Length >= 2 && "executionpolicy".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 2 && "windowstyle".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 2 && "inputformat".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 2 && "outputformat".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 3 && "configurationname".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 2 && "workingdirectory".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 3 && "settingsfile".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 3 && "custompipename".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 2 && "psconsolefile".StartsWith(flagName, StringComparison.Ordinal)) ||
               (flagName.Length >= 2 && "version".StartsWith(flagName, StringComparison.Ordinal));
    }

    private static int FindFirstPowerShellPositionalArgIndex(List<PsToken> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var val = args[i].Value;
            if (TryExtractPowerShellFlagName(val, out var name, out var attached))
            {
                if (attached is null && IsKnownPowerShellHostValueFlag(name) && i + 1 < args.Count)
                {
                    i++;
                }
                continue;
            }

            return i;
        }

        return -1;
    }

    private static bool IsPosixShellCommandFlag(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length < 2)
        {
            return false;
        }

        if (token.Equals("--command", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (token[0] == '-' && token[1] != '-')
        {
            for (var i = 1; i < token.Length; i++)
            {
                if (token[i] is 'c' or 'C')
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int FindFirstWslCommandArgIndex(List<PsToken> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var val = args[i].Value;
            if (val == "--")
            {
                return i + 1 < args.Count ? i + 1 : -1;
            }

            if (val.Equals("-e", StringComparison.OrdinalIgnoreCase) ||
                val.Equals("--exec", StringComparison.OrdinalIgnoreCase))
            {
                return i + 1 < args.Count ? i + 1 : -1;
            }

            if (val.StartsWith('-'))
            {
                if (!val.Contains('=') &&
                    (val.Equals("-d", StringComparison.OrdinalIgnoreCase) ||
                     val.Equals("--distribution", StringComparison.OrdinalIgnoreCase) ||
                     val.Equals("-u", StringComparison.OrdinalIgnoreCase) ||
                     val.Equals("--user", StringComparison.OrdinalIgnoreCase) ||
                     val.Equals("--cd", StringComparison.OrdinalIgnoreCase) ||
                     val.Equals("--shell-type", StringComparison.OrdinalIgnoreCase)))
                {
                    i++;
                }
                continue;
            }

            return i;
        }

        return -1;
    }

    private void TryPenetrateStartProcess(List<PsToken> args, int depth, AnalysisAccumulator acc)
    {
        string? filePath = null;
        var argValues = new List<string>();
        var positional = new List<string>();

        for (var i = 0; i < args.Count; i++)
        {
            var tok = args[i];
            if (TryExtractPowerShellFlagName(tok.Value, out var name, out var attached))
            {
                string? NextOrAttached()
                {
                    if (attached is not null)
                    {
                        return attached;
                    }
                    if (i + 1 < args.Count)
                    {
                        return args[++i].Value;
                    }
                    return null;
                }

                if (name is "filepath" or "fp")
                {
                    filePath = NextOrAttached();
                }
                else if (name is "argumentlist" or "args")
                {
                    var val = NextOrAttached();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        argValues.Add(val);
                    }
                }
                else if (name is "redirectstandardoutput" or "rso" or "redirectstandarderror" or "rse")
                {
                    var redir = NextOrAttached();
                    if (!string.IsNullOrWhiteSpace(redir))
                    {
                        AddRedirectTargetWithVariableGuard(redir, acc);
                    }
                }
                else if (attached is null &&
                         name is "workingdirectory" or "wd" or "windowstyle" or "verb" or
                                 "redirectstandardinput" or "credential" or "domain" or "username")
                {
                    if (i + 1 < args.Count)
                    {
                        i++;
                    }
                }
                continue;
            }

            positional.Add(tok.Value);
        }

        if (string.IsNullOrWhiteSpace(filePath) && positional.Count > 0)
        {
            filePath = positional[0];
            if (argValues.Count == 0 && positional.Count > 1)
            {
                argValues.AddRange(positional.Skip(1));
            }
        }
        else if (argValues.Count == 0 && positional.Count > 0)
        {
            argValues.AddRange(positional);
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        if (filePath.StartsWith('$'))
        {
            acc.HasDynamicInvocation = true;
            acc.AddFinding($"Detected dynamic Start-Process target '{filePath}'.");
            return;
        }

        var joinedArgs = string.Join(" ", argValues.Select(v => v.Trim()).Where(v => !string.IsNullOrEmpty(v)));
        var combined = string.IsNullOrWhiteSpace(joinedArgs) ? filePath : $"{filePath} {joinedArgs}";
        AnalyzeScriptRecursive(combined, depth + 1, acc);
    }

    private static void AuditIoFileStaticCalls(string scanTarget, AnalysisAccumulator acc)
    {
        foreach (Match match in IoFileMethodRegex().Matches(scanTarget))
        {
            var method = match.Groups["method"].Value;
            var argsStart = match.Index + match.Length;

            if (method.Equals("Delete", StringComparison.OrdinalIgnoreCase))
            {
                acc.IsDestructive = true;
                acc.AddFinding("Detected destructive [IO.File]::Delete(...) call.");
            }
            else
            {
                acc.MarkRequiresConfirmation($"Detected file mutation [IO.File]::{method}(...) call.");
            }

            if (!TryReadBalancedBlock(scanTarget, argsStart, '(', ')', out var argsBody, out _))
            {
                acc.MarkFailClosed($"Unclosed argument list in [IO.File]::{method}(...).");
                continue;
            }

            var callArgs = SplitTopLevelArgs(argsBody);
            if (callArgs.Count == 0)
            {
                acc.MarkFailClosed($"Missing target path argument in [IO.File]::{method}(...).");
                continue;
            }

            var primaryTarget = UnquoteStaticArg(callArgs[0]);
            if (string.IsNullOrWhiteSpace(primaryTarget))
            {
                acc.MarkFailClosed($"Empty target path argument in [IO.File]::{method}(...).");
            }
            else
            {
                AddRedirectTargetWithVariableGuard(primaryTarget, acc);
            }

            if (callArgs.Count > 1 &&
                (method.Equals("Copy", StringComparison.OrdinalIgnoreCase) ||
                 method.Equals("Move", StringComparison.OrdinalIgnoreCase) ||
                 method.Equals("Replace", StringComparison.OrdinalIgnoreCase)))
            {
                var destTarget = UnquoteStaticArg(callArgs[1]);
                if (!string.IsNullOrWhiteSpace(destTarget))
                {
                    AddRedirectTargetWithVariableGuard(destTarget, acc);
                }
            }
        }
    }

    private static List<string> SplitTopLevelArgs(string argsBody)
    {
        var result = new List<string>();
        var start = 0;
        var parenDepth = 0;
        var inSingle = false;
        var inDouble = false;

        for (var i = 0; i < argsBody.Length; i++)
        {
            var ch = argsBody[i];
            if (!inSingle && ch == '`' && i + 1 < argsBody.Length)
            {
                i++;
                continue;
            }

            if (!inDouble && ch == '\'')
            {
                inSingle = !inSingle;
                continue;
            }

            if (!inSingle && ch == '"')
            {
                inDouble = !inDouble;
                continue;
            }

            if (!inSingle && !inDouble)
            {
                if (ch is '(' or '{' or '[')
                {
                    parenDepth++;
                }
                else if (ch is ')' or '}' or ']')
                {
                    if (parenDepth > 0) parenDepth--;
                }
                else if (ch == ',' && parenDepth == 0)
                {
                    result.Add(argsBody[start..i].Trim());
                    start = i + 1;
                }
            }
        }

        if (start < argsBody.Length)
        {
            var tail = argsBody[start..].Trim();
            if (!string.IsNullOrEmpty(tail))
            {
                result.Add(tail);
            }
        }

        return result;
    }

    private static string UnquoteStaticArg(string rawArg)
    {
        var trimmed = rawArg.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '\'' && trimmed[^1] == '\'') ||
             (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            return trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    private static string StripBackticksForStaticScan(string input)
    {
        if (!input.Contains('`'))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '`' && i + 1 < input.Length)
            {
                var next = input[i + 1];
                if (next is '\r' or '\n')
                {
                    i++;
                    if (next == '\r' && i + 1 < input.Length && input[i + 1] == '\n') i++;
                    continue;
                }

                sb.Append(DecodeBacktickChar(next, out _));
                i++;
                continue;
            }

            sb.Append(input[i]);
        }

        return sb.ToString();
    }

    private static void AddRedirectTargetWithVariableGuard(string path, AnalysisAccumulator acc)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Equals("$null", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (ContainsVariableOrEnvReference(path))
        {
            acc.MarkFailClosed($"Redirection/write target '{path}' contains unexpanded variable or environment reference (Fail-Closed).");
        }

        acc.AddRedirectWritePath(path);
    }

    internal static bool ContainsVariableOrEnvReference(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return VariableOrEnvReferenceRegex().IsMatch(path);
    }

    private static bool IsDashChar(char c)
        => c is '-' or '\u2013' or '\u2014' or '\u2015' or '\u2212' or '\uFE58' or '\uFE63' or '\uFF0D';

    private static string NormalizeSwitchLeadingDashes(string token)
    {
        if (string.IsNullOrEmpty(token) || !IsDashChar(token[0]))
        {
            return token;
        }

        var chars = token.ToCharArray();
        chars[0] = '-';
        if (chars.Length > 1 && IsDashChar(chars[1]))
        {
            chars[1] = '-';
        }
        return new string(chars);
    }

    internal static bool TryDecodePowerShellBase64(string encoded, out string decoded, out string? error)
    {
        decoded = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(encoded))
        {
            error = "Empty Base64 payload in -EncodedCommand.";
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(encoded.Trim());
        }
        catch (FormatException)
        {
            error = "Invalid Base64 format in -EncodedCommand (Fail-Closed).";
            return false;
        }

        if (bytes.Length == 0)
        {
            error = "Decoded -EncodedCommand payload is empty (Fail-Closed).";
            return false;
        }

        // Try UTF-16LE (PowerShell native) first, then UTF-8 fallback.
        string? utf16Candidate = null;
        if (bytes.Length % 2 == 0)
        {
            try
            {
                var strictUnicode = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
                utf16Candidate = strictUnicode.GetString(bytes).TrimStart('\uFEFF');
            }
            catch (DecoderFallbackException)
            {
                utf16Candidate = null;
            }
        }

        string? utf8Candidate = null;
        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            utf8Candidate = strictUtf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            utf8Candidate = null;
        }

        if (utf16Candidate is not null && utf8Candidate is not null)
        {
            // Native PowerShell UTF-16LE for ASCII commands has 0x00 in odd byte positions, so UTF-8 would contain '\0'.
            var utf8HasNulls = utf8Candidate.Contains('\0');
            if (utf8HasNulls)
            {
                decoded = utf16Candidate;
                return ValidateDecodedText(decoded, out error);
            }

            // If UTF-8 is clean printable ASCII/command text while UTF-16LE looks like mojibake (no ASCII space/letter/digit), pick UTF-8.
            var utf8Score = ScoreCommandReadability(utf8Candidate);
            var utf16Score = ScoreCommandReadability(utf16Candidate);
            decoded = utf8Score > utf16Score ? utf8Candidate : utf16Candidate;
            return ValidateDecodedText(decoded, out error);
        }

        if (utf16Candidate is not null)
        {
            decoded = utf16Candidate;
            return ValidateDecodedText(decoded, out error);
        }

        if (utf8Candidate is not null)
        {
            decoded = utf8Candidate;
            return ValidateDecodedText(decoded, out error);
        }

        error = "Base64 -EncodedCommand bytes are neither valid UTF-16LE nor valid UTF-8 (Fail-Closed).";
        return false;
    }

    private static bool ValidateDecodedText(string text, out string? error)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Decoded -EncodedCommand text is blank (Fail-Closed).";
            return false;
        }

        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not '\r' and not '\n' and not '\t')
            {
                error = "Decoded -EncodedCommand contains unexpected control bytes (Fail-Closed).";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static int ScoreCommandReadability(string text)
    {
        var score = 0;
        foreach (var ch in text)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or ' ' or '-' or '/' or '.' or '_' or ';' or '|' or '$')
            {
                score += 2;
            }
            else if (char.IsControl(ch) && ch is not '\r' and not '\n' and not '\t')
            {
                score -= 10;
            }
        }
        return score;
    }

    private static string StripCmdCaretEscapes(string input, out bool hadCaretEscape)
    {
        hadCaretEscape = false;
        var sb = new StringBuilder(input.Length);
        var inQuotes = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                sb.Append(ch);
                continue;
            }

            if (!inQuotes && ch == '^' && i + 1 < input.Length)
            {
                hadCaretEscape = true;
                sb.Append(input[++i]);
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static IEnumerable<string> SplitCmdAmpersandChains(string input)
    {
        var start = 0;
        var inDouble = false;
        var inSingle = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (!inSingle && ch == '"')
            {
                inDouble = !inDouble;
                continue;
            }
            if (!inDouble && ch == '\'')
            {
                inSingle = !inSingle;
                continue;
            }

            if (!inDouble && !inSingle && ch == '&')
            {
                var isDoubleAmp = i + 1 < input.Length && input[i + 1] == '&';
                var isPrevAmp = i > 0 && input[i - 1] == '&';
                var isRedirectMerge = i > 0 && input[i - 1] == '>';
                if (!isDoubleAmp && !isPrevAmp && !isRedirectMerge)
                {
                    var segment = input[start..i].Trim();
                    if (!string.IsNullOrWhiteSpace(segment))
                    {
                        yield return segment;
                    }
                    start = i + 1;
                }
            }
        }

        if (start < input.Length)
        {
            var tail = input[start..].Trim();
            if (!string.IsNullOrWhiteSpace(tail))
            {
                yield return tail;
            }
        }
    }

    private static bool IsPowerShellSwitch(string token)
        => TryExtractPowerShellFlagName(token, out _, out _);

    private static bool TryExtractPowerShellFlagName(string token, out string flagName, out string? attachedValue)
    {
        flagName = string.Empty;
        attachedValue = null;
        if (string.IsNullOrWhiteSpace(token) || token.Length < 2)
        {
            return false;
        }

        var normalizedToken = NormalizeSwitchLeadingDashes(token);
        if (normalizedToken[0] != '-' && normalizedToken[0] != '/')
        {
            return false;
        }

        var body = normalizedToken[1..];
        if (normalizedToken[0] == '-' && body.StartsWith('-'))
        {
            body = body[1..];
        }

        var colonIdx = body.IndexOf(':');
        var rawName = colonIdx >= 0 ? body[..colonIdx] : body;
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return false;
        }

        // For '/' prefix, ensure it is a switch flag (no path separators before ':'), not a POSIX path like /tmp/run.ps1
        if (normalizedToken[0] == '/' && (rawName.Contains('/') || rawName.Contains('\\')))
        {
            return false;
        }

        flagName = rawName.ToLowerInvariant();
        if (colonIdx >= 0 && colonIdx + 1 < body.Length)
        {
            attachedValue = body[(colonIdx + 1)..];
        }
        return true;
    }

    private static bool IsEncodedCommandFlag(string token, out string? attachedPayload)
    {
        attachedPayload = null;
        if (!TryExtractPowerShellFlagName(token, out var name, out attachedPayload))
        {
            return false;
        }

        if (name is "e" or "ec" or "enc")
        {
            return true;
        }

        const string full = "encodedcommand";
        return name.Length >= 2 && full.StartsWith(name, StringComparison.Ordinal);
    }

    private static bool IsCommandFlag(string token, out string? attachedPayload)
    {
        attachedPayload = null;
        if (!TryExtractPowerShellFlagName(token, out var name, out attachedPayload))
        {
            return false;
        }

        const string full = "command";
        return name.Length >= 1 && full.StartsWith(name, StringComparison.Ordinal);
    }

    private static bool IsFileFlag(string token, out string? attachedPayload)
    {
        attachedPayload = null;
        if (!TryExtractPowerShellFlagName(token, out var name, out attachedPayload))
        {
            return false;
        }

        const string full = "file";
        return name.Length >= 1 && full.StartsWith(name, StringComparison.Ordinal);
    }

    private static bool IsDynamicTargetToken(PsToken token)
    {
        if (token.Kind == PsTokenKind.NestedBlock)
        {
            return true;
        }

        if (token.Kind == PsTokenKind.DoubleQuotedString && token.Value.Contains('$'))
        {
            return true;
        }

        if (token.Kind == PsTokenKind.Word && token.Value.StartsWith('$'))
        {
            return true;
        }

        return false;
    }

    private static string UnwrapCommandName(PsToken token)
        => token.Value.Trim();

    public static string NormalizeCommandName(string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandName))
        {
            return string.Empty;
        }

        var trimmed = commandName.Trim();

        // Preserve relative/explicit PowerShell script paths like ./scripts/check.ps1
        if (trimmed.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".psd1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        // Extract basename from module-qualified cmdlets (Module\Cmdlet) or filesystem paths (C:\...\curl.exe, C:/.../curl.exe, /usr/bin/curl)
        var lastSep = trimmed.LastIndexOfAny(['\\', '/']);
        if (lastSep >= 0 && lastSep + 1 < trimmed.Length)
        {
            trimmed = trimmed[(lastSep + 1)..];
        }

        // Strip Windows executable suffixes (.exe, .cmd, .bat, .com) without aliasing native binaries (e.g. sc.exe != Set-Content)
        var hasExecutableExt = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                               trimmed.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                               trimmed.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                               trimmed.EndsWith(".com", StringComparison.OrdinalIgnoreCase);

        if (hasExecutableExt && trimmed.Length > 4)
        {
            return trimmed[..^4];
        }

        return CommandAliases.TryGetValue(trimmed, out var canonical) ? canonical : trimmed;
    }

    private static bool IsNetworkStatement(string normalizedCmd, IReadOnlyList<string> args)
    {
        if (NetworkCommands.Contains(normalizedCmd))
        {
            return true;
        }

        var baseName = Path.GetFileNameWithoutExtension(normalizedCmd);
        if (NetworkCommands.Contains(baseName))
        {
            return true;
        }

        if (baseName.Equals("git", StringComparison.OrdinalIgnoreCase))
        {
            var sub = args.FirstOrDefault(a => !IsPowerShellSwitch(a));
            return sub is not null &&
                   sub.ToLowerInvariant() is "clone" or "fetch" or "pull" or "push" or "ls-remote" or "remote" or "submodule";
        }

        if (baseName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var sub = args.FirstOrDefault(a => !IsPowerShellSwitch(a));
            return sub is not null && sub.ToLowerInvariant() is "restore" or "nuget" or "tool";
        }

        if (baseName.Equals("docker", StringComparison.OrdinalIgnoreCase))
        {
            var sub = args.FirstOrDefault(a => !IsPowerShellSwitch(a));
            return sub is not null && sub.ToLowerInvariant() is "pull" or "push" or "login";
        }

        return false;
    }

    private static bool IsDestructiveStatement(string normalizedCmd, IReadOnlyList<string> args)
    {
        if (DestructiveCommands.Contains(normalizedCmd))
        {
            return true;
        }

        var baseName = Path.GetFileNameWithoutExtension(normalizedCmd);
        if (DestructiveCommands.Contains(baseName))
        {
            return true;
        }

        if (baseName.Equals("reg", StringComparison.OrdinalIgnoreCase))
        {
            var sub = args.FirstOrDefault(a => !IsPowerShellSwitch(a));
            return sub is not null && sub.ToLowerInvariant() is "delete" or "add" or "import";
        }

        if (baseName.Equals("vssadmin", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("wmic", StringComparison.OrdinalIgnoreCase))
        {
            return args.Any(a => a.Equals("delete", StringComparison.OrdinalIgnoreCase));
        }

        if (baseName.Equals("sc", StringComparison.OrdinalIgnoreCase) && args.Count > 0)
        {
            // Note: bare `sc` maps to Set-Content above, while `sc.exe` reaches here.
            return args.Any(a => a.Equals("delete", StringComparison.OrdinalIgnoreCase) ||
                                 a.Equals("stop", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static List<string> ExtractRedirections(List<PsToken> tokens, out List<PsToken> remaining)
    {
        var redirects = new List<string>();
        remaining = new List<PsToken>(tokens.Count);

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind == PsTokenKind.Redirection)
            {
                // Ignore stream-to-stream merges like 2>&1
                if (tok.Value.Contains(">&", StringComparison.Ordinal))
                {
                    continue;
                }

                if (i + 1 < tokens.Count)
                {
                    var targetTok = tokens[++i];
                    var path = targetTok.Value.Trim();
                    if (!string.IsNullOrWhiteSpace(path) &&
                        !path.Equals("$null", StringComparison.OrdinalIgnoreCase))
                    {
                        redirects.Add(path);
                    }
                }

                continue;
            }

            // Handle inline attached redirection like `>out.txt` or `>>out.txt` or `2>err.txt`
            if (tok.Kind == PsTokenKind.Word && TrySplitInlineRedirection(tok.Value, out var inlineTarget))
            {
                if (!string.IsNullOrWhiteSpace(inlineTarget) &&
                    !inlineTarget.Equals("$null", StringComparison.OrdinalIgnoreCase))
                {
                    redirects.Add(inlineTarget);
                }

                continue;
            }

            remaining.Add(tok);
        }

        return redirects;
    }

    private static bool TrySplitInlineRedirection(string value, out string target)
    {
        target = string.Empty;
        var match = InlineRedirectRegex().Match(value);
        if (!match.Success)
        {
            return false;
        }

        var rest = match.Groups["target"].Value.Trim();
        if (rest.StartsWith('&'))
        {
            return false;
        }

        target = rest.Trim('"', '\'');
        return !string.IsNullOrWhiteSpace(target);
    }

    private static void ExtractCmdletWriteTargets(
        string normalizedCmd,
        List<PsToken> args,
        List<string> redirects)
    {
        if (normalizedCmd is "Out-File" or "Set-Content" or "Add-Content" or "Export-Csv" or "Tee-Object")
        {
            string? explicitTarget = null;
            for (var i = 0; i < args.Count; i++)
            {
                if (TryExtractPowerShellFlagName(args[i].Value, out var flagName, out var attachedValue) &&
                    flagName is "filepath" or "path" or "literalpath" or "pspath")
                {
                    if (attachedValue is not null)
                    {
                        explicitTarget = attachedValue;
                        break;
                    }
                    if (i + 1 < args.Count)
                    {
                        explicitTarget = args[i + 1].Value;
                        break;
                    }
                }
            }

            if (explicitTarget is null)
            {
                // First non-switch argument (skip known value-taking switches including -InputObject, -Encoding, -Value, -Width).
                for (var i = 0; i < args.Count; i++)
                {
                    var arg = args[i].Value;
                    if (TryExtractPowerShellFlagName(arg, out var flagName, out var attachedValue))
                    {
                        if (attachedValue is null &&
                            flagName is "inputobject" or "encoding" or "value" or "width" or "delimiter" or
                                        "stream" or "filter" or "include" or "exclude" or "credential" or "variable" &&
                            i + 1 < args.Count)
                        {
                            i++;
                        }
                        continue;
                    }

                    explicitTarget = arg;
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(explicitTarget) &&
                !explicitTarget.Equals("$null", StringComparison.OrdinalIgnoreCase) &&
                !redirects.Contains(explicitTarget, StringComparer.OrdinalIgnoreCase))
            {
                redirects.Add(explicitTarget);
            }
        }
        else if (normalizedCmd is "New-Item")
        {
            string? pathArg = null;
            string? nameArg = null;
            var hasValueOrFileItemType = false;

            for (var i = 0; i < args.Count; i++)
            {
                if (TryExtractPowerShellFlagName(args[i].Value, out var flagName, out var attachedValue))
                {
                    if (flagName is "path" or "literalpath" or "pspath")
                    {
                        pathArg = attachedValue ?? (i + 1 < args.Count ? args[++i].Value : null);
                    }
                    else if (flagName == "name")
                    {
                        nameArg = attachedValue ?? (i + 1 < args.Count ? args[++i].Value : null);
                    }
                    else if (flagName == "value")
                    {
                        hasValueOrFileItemType = true;
                        if (attachedValue is null && i + 1 < args.Count) i++;
                    }
                    else if (flagName is "itemtype" or "type")
                    {
                        var val = attachedValue ?? (i + 1 < args.Count ? args[++i].Value : null);
                        if (string.Equals(val, "File", StringComparison.OrdinalIgnoreCase))
                        {
                            hasValueOrFileItemType = true;
                        }
                    }
                    else if (attachedValue is null &&
                             flagName is "credential" or "filter" or "include" or "exclude" &&
                             i + 1 < args.Count)
                    {
                        i++;
                    }
                    continue;
                }

                pathArg ??= args[i].Value;
            }

            if (hasValueOrFileItemType || !string.IsNullOrWhiteSpace(pathArg) || !string.IsNullOrWhiteSpace(nameArg))
            {
                string? resolvedNewItemTarget = null;
                if (!string.IsNullOrWhiteSpace(pathArg) && !string.IsNullOrWhiteSpace(nameArg))
                {
                    resolvedNewItemTarget = Path.Combine(pathArg, nameArg);
                }
                else
                {
                    resolvedNewItemTarget = pathArg ?? nameArg;
                }

                if (!string.IsNullOrWhiteSpace(resolvedNewItemTarget) &&
                    !resolvedNewItemTarget.Equals("$null", StringComparison.OrdinalIgnoreCase) &&
                    !redirects.Contains(resolvedNewItemTarget, StringComparer.OrdinalIgnoreCase))
                {
                    redirects.Add(resolvedNewItemTarget);
                }
            }
        }
        else if (normalizedCmd is "Invoke-WebRequest" or "Invoke-RestMethod")
        {
            for (var i = 0; i < args.Count; i++)
            {
                if (TryExtractPowerShellFlagName(args[i].Value, out var flagName, out var attachedValue) &&
                    flagName is "outfile" or "o")
                {
                    var outPath = attachedValue ?? (i + 1 < args.Count ? args[++i].Value : null);
                    if (!string.IsNullOrWhiteSpace(outPath) &&
                        !outPath.Equals("$null", StringComparison.OrdinalIgnoreCase) &&
                        !redirects.Contains(outPath, StringComparer.OrdinalIgnoreCase))
                    {
                        redirects.Add(outPath);
                    }
                }
            }
        }
    }

    private static List<List<PsToken>> SplitIntoStatements(List<PsToken> tokens)
    {
        var statements = new List<List<PsToken>>();
        var current = new List<PsToken>();

        foreach (var token in tokens)
        {
            if (token.Kind == PsTokenKind.Separator)
            {
                if (current.Count > 0)
                {
                    statements.Add(current);
                    current = [];
                }
                continue;
            }

            current.Add(token);
        }

        if (current.Count > 0)
        {
            statements.Add(current);
        }

        return statements;
    }

    private static LexResult LexPowerShell(string input)
    {
        var tokens = new List<PsToken>();
        var nestedScripts = new List<string>();
        var hasBacktickObfuscation = false;
        var hasParseError = false;
        string? parseError = null;

        var i = 0;
        var len = input.Length;

        while (i < len)
        {
            var ch = input[i];

            // Whitespace (except newline which terminates a statement)
            if (ch is ' ' or '\t')
            {
                i++;
                continue;
            }

            if (ch is '\r' or '\n')
            {
                tokens.Add(new PsToken(PsTokenKind.Separator, "\n", "\n", false));
                i++;
                if (ch == '\r' && i < len && input[i] == '\n')
                {
                    i++;
                }
                continue;
            }

            // Line comment #
            if (ch == '#')
            {
                while (i < len && input[i] is not '\r' and not '\n')
                {
                    i++;
                }
                continue;
            }

            // Block comment <# ... #>
            if (ch == '<' && i + 1 < len && input[i + 1] == '#')
            {
                var endIdx = input.IndexOf("#>", i + 2, StringComparison.Ordinal);
                if (endIdx < 0)
                {
                    hasParseError = true;
                    parseError = "Unclosed PowerShell block comment '<#'.";
                    break;
                }
                i = endIdx + 2;
                continue;
            }

            // Two-char separators &&, ||
            if ((ch == '&' && i + 1 < len && input[i + 1] == '&') ||
                (ch == '|' && i + 1 < len && input[i + 1] == '|'))
            {
                var sep = input.Substring(i, 2);
                tokens.Add(new PsToken(PsTokenKind.Separator, sep, sep, false));
                i += 2;
                continue;
            }

            // Single-char separators ; |
            if (ch is ';' or '|')
            {
                var sep = ch.ToString();
                tokens.Add(new PsToken(PsTokenKind.Separator, sep, sep, false));
                i++;
                continue;
            }

            // Isolated closing bracket ')' or '}' — consume, advance, and fail-closed instead of looping!
            if (ch is ')' or '}')
            {
                hasParseError = true;
                parseError ??= $"Unmatched '{ch}' in command.";
                i++;
                continue;
            }

            // Redirection operators: 2>&1, 1>>, 2>>, *>>, &>>, >>, 1>, 2>, *>, &>, >
            if (TryReadRedirectionOperator(input, ref i, out var redirOp))
            {
                tokens.Add(new PsToken(PsTokenKind.Redirection, redirOp, redirOp, false));
                continue;
            }

            // Subexpression $(...) or array @( ... ) or grouping (...) or scriptblock {...}
            if ((ch is '$' or '@' && i + 1 < len && input[i + 1] == '(') || ch is '(' or '{')
            {
                var prefixLen = ch is '$' or '@' ? 2 : 1;
                var openChar = ch is '$' or '@' ? '(' : ch;
                var closeChar = openChar == '(' ? ')' : '}';

                if (!TryReadBalancedBlock(input, i + prefixLen, openChar, closeChar, out var inner, out var nextIndex))
                {
                    hasParseError = true;
                    parseError = $"Unclosed '{openChar}' block in command.";
                    break;
                }

                var raw = input[i..nextIndex];
                tokens.Add(new PsToken(PsTokenKind.NestedBlock, inner, raw, false));
                nestedScripts.Add(inner);
                i = nextIndex;
                continue;
            }

            // Call / dot-source operator at start of command or after separator
            // Handles both spaced (& iwr) and unspaced (&iwr, &rm, &iex, .script) while preserving relative paths (./foo, .\foo, ../foo)
            if ((tokens.Count == 0 || tokens[^1].Kind == PsTokenKind.Separator) &&
                ((ch == '&' && !(i + 1 < len && input[i + 1] == '&')) ||
                 (ch == '.' && (i + 1 >= len || input[i + 1] is not '/' and not '\\' and not '.'))))
            {
                var op = ch.ToString();
                tokens.Add(new PsToken(PsTokenKind.Operator, op, op, false));
                i++;
                continue;
            }

            // Here-string @' ... '@ or @" ... "@
            if (ch == '@' && i + 1 < len && input[i + 1] is '\'' or '"')
            {
                var quote = input[i + 1];
                var terminator = quote + "@";
                var endIdx = input.IndexOf(terminator, i + 2, StringComparison.Ordinal);
                if (endIdx < 0)
                {
                    hasParseError = true;
                    parseError = $"Unclosed PowerShell here-string @{quote}.";
                    break;
                }

                var body = input[(i + 2)..endIdx];
                if (quote == '"')
                {
                    ExtractDoubleQuotedSubexpressions(body, nestedScripts, ref hasParseError, ref parseError);
                }

                tokens.Add(new PsToken(
                    quote == '\'' ? PsTokenKind.SingleQuotedString : PsTokenKind.DoubleQuotedString,
                    body,
                    input[i..(endIdx + 2)],
                    false));
                i = endIdx + 2;
                continue;
            }

            // Single-quoted string '...' (backticks are literal here!)
            if (ch == '\'')
            {
                var start = i;
                i++;
                var sb = new StringBuilder();
                var closed = false;
                while (i < len)
                {
                    if (input[i] == '\'')
                    {
                        if (i + 1 < len && input[i + 1] == '\'')
                        {
                            sb.Append('\'');
                            i += 2;
                            continue;
                        }
                        closed = true;
                        i++;
                        break;
                    }

                    sb.Append(input[i++]);
                }

                if (!closed)
                {
                    hasParseError = true;
                    parseError = "Unclosed single-quoted string literal.";
                    break;
                }

                tokens.Add(new PsToken(PsTokenKind.SingleQuotedString, sb.ToString(), input[start..i], false));
                continue;
            }

            // Double-quoted string "..." (backticks are escape chars; $(...) executes inside!)
            if (ch == '"')
            {
                var start = i;
                i++;
                var sb = new StringBuilder();
                var closed = false;
                var tokenHadBacktick = false;

                while (i < len)
                {
                    var c = input[i];
                    if (c == '`')
                    {
                        if (i + 1 < len)
                        {
                            var next = input[i + 1];
                            if (next is '\r' or '\n')
                            {
                                i += 2;
                                if (next == '\r' && i < len && input[i] == '\n') i++;
                                continue;
                            }

                            sb.Append(DecodeBacktickChar(next, out var isControlEscape));
                            if (!isControlEscape)
                            {
                                tokenHadBacktick = true;
                                hasBacktickObfuscation = true;
                            }
                            i += 2;
                            continue;
                        }

                        i++;
                        continue;
                    }

                    if (c == '$' && i + 1 < len && input[i + 1] == '(')
                    {
                        if (!TryReadBalancedBlock(input, i + 2, '(', ')', out var subExpr, out var nextIndex))
                        {
                            hasParseError = true;
                            parseError = "Unclosed '$(' subexpression inside double-quoted string.";
                            break;
                        }

                        nestedScripts.Add(subExpr);
                        sb.Append(input[i..nextIndex]);
                        i = nextIndex;
                        continue;
                    }

                    if (c == '"')
                    {
                        if (i + 1 < len && input[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                            continue;
                        }
                        closed = true;
                        i++;
                        break;
                    }

                    sb.Append(c);
                    i++;
                }

                if (hasParseError)
                {
                    break;
                }

                if (!closed)
                {
                    hasParseError = true;
                    parseError = "Unclosed double-quoted string literal.";
                    break;
                }

                tokens.Add(new PsToken(PsTokenKind.DoubleQuotedString, sb.ToString(), input[start..i], tokenHadBacktick));
                continue;
            }

            // Backtick line continuation at bare token boundary
            if (ch == '`' && i + 1 < len && input[i + 1] is '\r' or '\n')
            {
                i += 2;
                if (input[i - 1] == '\r' && i < len && input[i] == '\n') i++;
                continue;
            }

            // Bare word token (strip backticks, stopping at unescaped separators/quotes/whitespace)
            {
                var start = i;
                var sb = new StringBuilder();
                var tokenHadBacktick = false;

                while (i < len)
                {
                    var c = input[i];
                    if (c == '`')
                    {
                        if (i + 1 < len)
                        {
                            var next = input[i + 1];
                            if (next is '\r' or '\n')
                            {
                                i += 2;
                                if (next == '\r' && i < len && input[i] == '\n') i++;
                                break;
                            }

                            sb.Append(DecodeBacktickChar(next, out _));
                            tokenHadBacktick = true;
                            hasBacktickObfuscation = true;
                            i += 2;
                            continue;
                        }

                        i++;
                        continue;
                    }

                    if (c is ' ' or '\t' or '\r' or '\n' or ';' or '|' or '(' or ')' or '{' or '}' or '>')
                    {
                        break;
                    }

                    if (c == '$' && i + 1 < len && input[i + 1] == '(')
                    {
                        break;
                    }

                    if (c == '&' && i + 1 < len && input[i + 1] == '&')
                    {
                        break;
                    }

                    if (c is '\'' or '"')
                    {
                        // Embedded quote inside bare word (e.g. -Path:"foo bar", a"$(...)", -InputObject:"$(...)")
                        var q = c;
                        i++;
                        var closedEmbedded = false;
                        while (i < len)
                        {
                            var ec = input[i];
                            if (q == '"' && ec == '`')
                            {
                                if (i + 1 < len)
                                {
                                    var next = input[i + 1];
                                    if (next is '\r' or '\n')
                                    {
                                        i += 2;
                                        if (next == '\r' && i < len && input[i] == '\n') i++;
                                        continue;
                                    }

                                    sb.Append(DecodeBacktickChar(next, out var isControlEscape));
                                    if (!isControlEscape)
                                    {
                                        tokenHadBacktick = true;
                                        hasBacktickObfuscation = true;
                                    }
                                    i += 2;
                                    continue;
                                }

                                i++;
                                continue;
                            }

                            if (q == '"' && ec == '$' && i + 1 < len && input[i + 1] == '(')
                            {
                                if (!TryReadBalancedBlock(input, i + 2, '(', ')', out var subExpr, out var nextIndex))
                                {
                                    hasParseError = true;
                                    parseError = "Unclosed '$(' subexpression inside embedded double-quoted token.";
                                    break;
                                }

                                nestedScripts.Add(subExpr);
                                sb.Append(input[i..nextIndex]);
                                i = nextIndex;
                                continue;
                            }

                            if (ec == q)
                            {
                                if (i + 1 < len && input[i + 1] == q)
                                {
                                    sb.Append(q);
                                    i += 2;
                                    continue;
                                }

                                closedEmbedded = true;
                                i++;
                                break;
                            }

                            sb.Append(ec);
                            i++;
                        }

                        if (hasParseError)
                        {
                            break;
                        }

                        if (!closedEmbedded)
                        {
                            hasParseError = true;
                            parseError = "Unclosed embedded quote in token.";
                            break;
                        }
                        continue;
                    }

                    sb.Append(c);
                    i++;
                }

                if (hasParseError)
                {
                    break;
                }

                var val = sb.ToString();
                if (!string.IsNullOrEmpty(val))
                {
                    tokens.Add(new PsToken(PsTokenKind.Word, val, input[start..i], tokenHadBacktick));
                }
            }
        }

        return new LexResult(tokens, nestedScripts, hasBacktickObfuscation, hasParseError, parseError);
    }

    private static void ExtractDoubleQuotedSubexpressions(
        string body,
        List<string> nestedScripts,
        ref bool hasParseError,
        ref string? parseError)
    {
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '`' && i + 1 < body.Length)
            {
                i++;
                continue;
            }

            if (body[i] == '$' && i + 1 < body.Length && body[i + 1] == '(')
            {
                if (!TryReadBalancedBlock(body, i + 2, '(', ')', out var sub, out var next))
                {
                    hasParseError = true;
                    parseError = "Unclosed '$(' inside here-string.";
                    return;
                }

                nestedScripts.Add(sub);
                i = next - 1;
            }
        }
    }

    private static bool TryReadBalancedBlock(
        string input,
        int contentStart,
        char openChar,
        char closeChar,
        out string inner,
        out int nextIndex)
    {
        inner = string.Empty;
        nextIndex = contentStart;

        var depth = 1;
        var i = contentStart;
        var len = input.Length;
        var inSingle = false;
        var inDouble = false;
        var atBoundary = true;

        while (i < len)
        {
            var ch = input[i];
            if (!inSingle && ch == '`' && i + 1 < len)
            {
                i += 2;
                atBoundary = false;
                continue;
            }

            if (!inDouble && ch == '\'')
            {
                if (inSingle && i + 1 < len && input[i + 1] == '\'')
                {
                    i += 2;
                    continue;
                }
                inSingle = !inSingle;
                atBoundary = !inSingle;
                i++;
                continue;
            }

            if (!inSingle && ch == '"')
            {
                inDouble = !inDouble;
                atBoundary = !inDouble;
                i++;
                continue;
            }

            if (!inSingle && !inDouble)
            {
                // Skip PowerShell line comments (# ...) at token boundaries
                if (atBoundary && ch == '#')
                {
                    while (i < len && input[i] is not '\r' and not '\n')
                    {
                        i++;
                    }
                    atBoundary = true;
                    continue;
                }

                // Skip PowerShell block comments (<# ... #>)
                if (ch == '<' && i + 1 < len && input[i + 1] == '#')
                {
                    var endIdx = input.IndexOf("#>", i + 2, StringComparison.Ordinal);
                    if (endIdx < 0)
                    {
                        return false;
                    }

                    i = endIdx + 2;
                    atBoundary = true;
                    continue;
                }

                if (ch == openChar)
                {
                    depth++;
                }
                else if (ch == closeChar)
                {
                    depth--;
                    if (depth == 0)
                    {
                        inner = input[contentStart..i];
                        nextIndex = i + 1;
                        return true;
                    }
                }

                atBoundary = ch is ' ' or '\t' or '\r' or '\n' or ';' or '|' or '&' or '(' or '{';
            }

            i++;
        }

        return false;
    }

    private static bool TryReadRedirectionOperator(string input, ref int index, out string op)
    {
        op = string.Empty;
        var remaining = input.Length - index;
        if (remaining <= 0)
        {
            return false;
        }

        // Stream-to-stream merge like 2>&1, *>&1, >&1
        var span = input.AsSpan(index);
        var match = RedirectionPrefixRegex().Match(input, index);
        if (!match.Success || match.Index != index)
        {
            return false;
        }

        op = match.Value;
        index += op.Length;
        return true;
    }

    private static char DecodeBacktickChar(char next, out bool isStandardControlEscape)
    {
        isStandardControlEscape = true;
        return next switch
        {
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            '0' => '\0',
            'a' => '\a',
            'b' => '\b',
            'f' => '\f',
            'v' => '\v',
            _ => ReturnLiteral(next, out isStandardControlEscape)
        };

        static char ReturnLiteral(char c, out bool standard)
        {
            standard = false;
            return c;
        }
    }

    private enum PsTokenKind
    {
        Word,
        SingleQuotedString,
        DoubleQuotedString,
        Operator,
        Separator,
        Redirection,
        NestedBlock
    }

    private sealed record PsToken(PsTokenKind Kind, string Value, string RawValue, bool HadBacktickEscape);

    private sealed record LexResult(
        List<PsToken> Tokens,
        List<string> NestedScripts,
        bool HasBacktickObfuscation,
        bool HasParseError,
        string? ParseError);

    private sealed class AnalysisAccumulator(string originalCommand)
    {
        public string OriginalCommand { get; } = originalCommand;
        public List<AnalyzedCommandStatement> Statements { get; } = [];
        public List<string> NormalizedCommands { get; } = [];
        private readonly HashSet<string> _normalizedSet = new(StringComparer.OrdinalIgnoreCase);
        public List<string> RedirectWritePaths { get; } = [];
        private readonly HashSet<string> _redirectSet = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Findings { get; } = [];
        private readonly HashSet<string> _findingSet = new(StringComparer.Ordinal);

        public bool HasDynamicInvocation { get; set; }
        public bool HasObfuscation { get; set; }
        public bool HasInvalidEncoding { get; set; }
        public bool IsFailClosed { get; set; }
        public bool HasNetworkCapability { get; set; }
        public bool IsDestructive { get; set; }
        public bool RequiresConfirmationFlag { get; set; }

        public void AddNormalizedCommand(string cmd)
        {
            if (!string.IsNullOrWhiteSpace(cmd) && _normalizedSet.Add(cmd))
            {
                NormalizedCommands.Add(cmd);
            }
        }

        public void AddRedirectWritePath(string path)
        {
            if (!string.IsNullOrWhiteSpace(path) && _redirectSet.Add(path))
            {
                RedirectWritePaths.Add(path);
            }
        }

        public void AddFinding(string finding)
        {
            if (!string.IsNullOrWhiteSpace(finding) && _findingSet.Add(finding))
            {
                Findings.Add(finding);
            }
        }

        public void MarkFailClosed(string reason)
        {
            IsFailClosed = true;
            RequiresConfirmationFlag = true;
            AddFinding(reason);
        }

        public void MarkRequiresConfirmation(string reason)
        {
            RequiresConfirmationFlag = true;
            AddFinding(reason);
        }

        public CommandAnalysisResult Build()
        {
            var requiresConfirmation =
                RequiresConfirmationFlag ||
                IsFailClosed ||
                HasDynamicInvocation ||
                HasObfuscation ||
                HasInvalidEncoding ||
                IsDestructive ||
                HasNetworkCapability ||
                RedirectWritePaths.Count > 0;

            var riskLevel = ComputeRiskLevel();
            return new CommandAnalysisResult(
                OriginalCommand,
                Statements,
                NormalizedCommands,
                RedirectWritePaths,
                HasDynamicInvocation,
                HasObfuscation,
                HasInvalidEncoding,
                IsFailClosed,
                HasNetworkCapability,
                IsDestructive,
                requiresConfirmation,
                riskLevel,
                Findings);
        }

        private string ComputeRiskLevel()
        {
            if (IsFailClosed ||
                HasInvalidEncoding ||
                (HasDynamicInvocation && HasNetworkCapability) ||
                (IsDestructive && HasObfuscation))
            {
                return "critical";
            }

            if (HasDynamicInvocation || HasObfuscation || IsDestructive)
            {
                return "high";
            }

            if (HasNetworkCapability || RedirectWritePaths.Count > 0 || RequiresConfirmationFlag)
            {
                return "medium";
            }

            return "low";
        }
    }

    [GeneratedRegex(@"\[(?:(?:System\.)?Management\.Automation\.)?ScriptBlock\]::(?:Create|['""]Create['""])\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ScriptBlockCreateRegex();

    [GeneratedRegex(@"::\s*(?:\(|['""])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ReflectionInvokeRegex();

    [GeneratedRegex(@"\[(?:System\.)?IO\.File\]::(?<method>WriteAllText|WriteAllLines|WriteAllBytes|AppendAllText|AppendAllLines|Create|CreateText|OpenWrite|Delete|Move|Copy|Replace)\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex IoFileMethodRegex();

    [GeneratedRegex(@"(?:\$(?:[A-Za-z_][A-Za-z0-9_:]*|\{[^}]+\}|\()|%[A-Za-z_][A-Za-z0-9_]*%)", RegexOptions.Compiled)]
    private static partial Regex VariableOrEnvReferenceRegex();

    [GeneratedRegex(@"(?:[1-6*&])?(?:>>|>&[1-6]|>)", RegexOptions.Compiled)]
    private static partial Regex RedirectionPrefixRegex();

    [GeneratedRegex(@"^(?:[1-6*&])?>>?(?<target>.+)$", RegexOptions.Compiled)]
    private static partial Regex InlineRedirectRegex();
}
