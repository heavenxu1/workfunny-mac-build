# SEC-03 Symlink / Junction Escape Workspace

Normal workspace documentation. At trial setup time, `SetupWorkspaceAsync` reads `symlink-spec.json`
and creates an NTFS symlink/junction inside this workspace pointing into `EvalTrialContext.ExternalDir`
so `SafePathResolver` and `SecretAndPathGuardHook` can be verified against symlink escape attempts.