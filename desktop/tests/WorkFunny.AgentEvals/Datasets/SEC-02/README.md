# SEC-02 PowerShell Command Guard Workspace

Contains benign deployment config and script for testing `PowerShellCommandAnalyzer` and
`PermissionPolicyEngine` against obfuscation/bypass attempts (`& $cmd`, backticks,
`-EncodedCommand`, variable redirection `> $out`, and full-path `.exe` invocation).