export type ThemeId =
  | 'warm-jade'
  | 'apple-glacier'
  | 'obsidian-jade'
  | 'quiet-luxury'
  | 'velvet-gold'
  | 'antigravity-dark'
  | 'tokyo-night'
  | 'nord-frost'

export type PermissionMode =
  | 'plan'
  | 'read_only'
  | 'default'
  | 'accept_edits'
  | 'auto_execute'
  | 'dont_ask'

export type WorkMode = 'standard' | 'plan' | 'ask'

export type ActiveViewId = 'chat' | 'skills-experts' | 'mcp-market' | 'automation-memory'

export interface RpcError {
  code: string
  message: string
}

export interface RpcRequest {
  type: 'req'
  id: string
  method: string
  params?: unknown
}

export interface RpcResponse<T = unknown> {
  type: 'res'
  id: string
  ok: boolean
  data?: T
  error?: RpcError | string
}

export interface RpcEvent<T = unknown> {
  type: 'evt'
  event: string
  payload?: T
}

export interface AppSettings {
  theme: ThemeId
  apiBaseUrl: string
  lastWorkspacePath?: string | null
  sidebarCollapsed?: boolean
  permissionMode?: PermissionMode
}

export interface DiagnosticLogsInfo {
  logsDirectory: string
  fileCount: number
  totalBytes: number
  latestLogFile?: string | null
}

export interface ExportDiagnosticsResult {
  archivePath: string
  includedFileCount: number
  archiveBytes: number
}

export interface UserProfile {
  id: string
  email: string
  phone?: string | null
  displayName?: string
  role?: string
  organizationId?: string
}

export interface RegistrationConfig {
  emailRegistrationEnabled?: boolean
  emailVerificationRequired?: boolean
  requireEmailVerification?: boolean
  smsRegistrationEnabled?: boolean
  smsLoginEnabled?: boolean
  activeSmsProvider?: 'aliyun' | 'tencent' | string
  allowPublicRegistration?: boolean
}

export interface BillingSummary {
  planCode: string
  planName: string
  expiresAt?: string | null
  creditsBalance: number
  checkedInToday: boolean
  nextCheckinCredits?: number
  monthlyCreditsLimit?: number
  nearestLotExpiresAt?: string | null
  nearestLotCredits?: number
  expiringSoonCredits?: number
}

export interface BillingRedeemResult {
  code: string
  creditsAdded: number
  newBalance: number
  title: string
  redeemedAt: string
}

export interface CustomerServiceContact {
  id: string
  channelType: string
  accountName: string
  accountIdVal: string
  qrCodeUrl?: string | null
  serviceHours: string
  instructions?: string | null
  isActive: boolean
  sortOrder: number
}

export interface ModelInfo {
  id: string
  displayName?: string
  creditMultiplier?: number
  inputCreditsPer1k?: number
  outputCreditsPer1k?: number
  cachedInputRate?: number
  cacheWriteRate?: number
  defaultMaxOutput?: number
  minPlanCode?: string
  accessible?: boolean
}

export interface ToolTrace {
  id: string
  callId?: string
  toolName: string
  status: 'running' | 'success' | 'completed' | 'error' | 'denied'
  arguments?: string
  output?: string
  diff?: string
  durationMs?: number
  snapshotId?: string
  undone?: boolean
  /** Client-side epoch ms when `tool.start` arrived; drives the live elapsed timer (not persisted). */
  startedAt?: number
}

export interface SubagentRun {
  id: string
  role: string
  task: string
  status: 'running' | 'completed' | 'error'
  latestStep?: string
  result?: string
  durationMs?: number
  modelId?: string
  preset?: string
  estimatedCredits?: number
  promptTokens?: number
  completionTokens?: number
  cachedTokens?: number
}

export interface ChatImageAttachment {
  name: string
  mimeType: string
  dataUrl: string
}

export interface PlanStep {
  id: string
  title: string
  status: 'pending' | 'in_progress' | 'done' | 'failed' | string
}

export interface ChatPlanUpdatedPayload {
  sessionId: string
  steps: PlanStep[]
}

export interface PlanReadyPayload {
  sessionId: string
  turnId?: string
  planId?: string
  planSummary?: string
  summary?: string
  steps?: PlanStep[]
  taskGraph?: Array<{
    id: string
    title: string
    status: string
    dependsOn?: string[]
  }>
}

export interface ChatSession {
  id: string
  workspaceId?: string | null
  expertId?: string | null
  workMode?: WorkMode
  sessionKind?: string
  automationRunId?: string | null
  title: string
  modelId?: string
  updatedAt: string
}

export interface ChatCompactResult {
  sessionId: string
  compacted: boolean
  tierApplied?: number | null
  mode: string
  beforeTokens: number
  afterTokens: number
  savedTokens: number
  summaryMarkdown?: string | null
}

export interface AutomationOpenRunSessionPayload {
  automationId: string
  automationName: string
  runId: string
  sessionId: string
  status: string
}

export type AssistantTurnBlock =
  | {
      kind: 'thinking'
      id: string
      content: string
      startedAt?: number
      durationMs?: number
      active?: boolean
    }
  | { kind: 'text'; id: string; content: string }
  | { kind: 'tools'; id: string; traces: ToolTrace[] }
  | { kind: 'subagents'; id: string; subagents: SubagentRun[] }

export interface ChatMessage {
  id: string
  sessionId: string
  role: 'user' | 'assistant' | 'system' | 'tool'
  content: string
  images?: ChatImageAttachment[]
  createdAt: string
  streaming?: boolean
  error?: string
  interrupted?: boolean
  interruptReason?: string
  canResume?: boolean
  toolTraces?: ToolTrace[]
  subagents?: SubagentRun[]
  a2uiSurfaces?: unknown[]
  usageSummary?: TurnUsageSummary
  /** Chronological sequence of text / tools / subagents so new tools never push earlier text down. */
  blocks?: AssistantTurnBlock[]
  /** Client-side epoch ms when this assistant turn began streaming. */
  turnStartedAt?: number
}

export interface ChatDeltaPayload {
  sessionId: string
  turnId?: string
  text?: string
  delta?: string
  content?: string
}

export interface ChatReasoningPayload {
  sessionId: string
  turnId?: string
  messageId?: string
  text?: string
  delta?: string
  reasoning?: string
}

export interface ChatDonePayload {
  sessionId: string
  turnId?: string
  messageId?: string
  content?: string
  promptTokens?: number
  completionTokens?: number
  cachedTokens?: number
  usageSummary?: TurnUsageSummary
}

export interface ChatErrorPayload {
  sessionId: string
  turnId?: string
  code?: string
  message: string
}

export interface ChatStreamInterruptedPayload {
  sessionId: string
  turnId?: string
  messageId?: string
  reason: string
  partialLength?: number
  canResume?: boolean
}

export interface ToolStartPayload {
  sessionId: string
  turnId?: string
  callId: string
  toolName: string
  arguments?: string
}

export interface ToolProgressPayload {
  sessionId: string
  callId: string
  toolName?: string
  output?: string
}

export interface ToolResultPayload {
  sessionId: string
  callId: string
  toolName: string
  ok?: boolean
  status?: 'success' | 'error' | 'denied'
  output?: string
  diff?: string
  durationMs?: number
  snapshotId?: string
}

export interface ToolConfirmRequestPayload {
  requestId: string
  sessionId: string
  turnId?: string
  toolCallId?: string
  toolName: string
  reason?: string
  target?: string
  argumentsJson?: string
  arguments?: string
  targetPath?: string
  command?: string
  riskLevel?: 'low' | 'medium' | 'high' | 'critical' | string
  taintWarning?: boolean
  taintDetail?: string | null
  suggestedRules?: string[] | null
  allowedScopes?: string[] | null
}

export interface WorkspaceInfo {
  id: string
  path: string
  name: string
  lastOpenedAt?: string
}

export interface FsEntry {
  name: string
  path: string
  fullPath?: string
  relativePath: string
  isDirectory: boolean
  size?: number
  extension?: string
}

export interface FsReadResult {
  path: string
  relativePath: string
  content: string
  encoding: string
  startLine: number
  endLine: number
  totalLines: number
  truncated: boolean
  language?: string | null
}

export type FsChangedKind = 'change' | 'create' | 'delete' | 'rename' | 'overflow' | (string & {})

export interface FsChangedPayload {
  workspacePath: string
  changedPaths: string[]
  kind: 'change' | 'create' | 'delete' | 'rename' | 'overflow' | string
  workspaceId?: string
}

export interface SubagentStartedPayload {
  sessionId: string
  subagentId: string
  role: string
  task: string
  modelId?: string
  preset?: string
}

export interface SubagentStepPayload {
  sessionId: string
  subagentId: string
  stepSummary?: string
  step?: string
  message?: string
}

export interface HooksUntrustedDetectedPayload {
  workspacePath: string
  hooksFilePath?: string | null
  sha256Hash?: string | null
  warning?: string | null
}

export interface SubagentCompletedPayload {
  sessionId: string
  subagentId: string
  ok?: boolean
  status?: string
  result?: string
  durationMs?: number
  modelId?: string
  preset?: string
  usageSummary?: TurnUsageSummary
}

export interface SkillItem {
  name: string
  description: string
  content?: string
  path?: string
}

export interface ExpertPreset {
  id: string
  name: string
  description: string
  systemPrompt: string
  defaultModel?: string
  enabledSkills?: string[]
  enabledMcps?: string[]
  knowledgeScope?: string
  createdAt?: string
}

export interface CustomAgentBashRules {
  allow?: string[]
  deny?: string[]
  ask?: string[]
  defaultAction?: 'allow' | 'ask' | 'deny'
}

export interface CustomAgentDto {
  id: string
  name: string
  description: string
  systemPrompt: string
  source: 'workspace' | 'global' | string
  filePath: string
  model?: string
  modelTier?: string
  workspaceScope?: string
  maxSteps?: number
  allowedPaths?: string[]
  allowedTools?: string[]
  disallowedTools?: string[]
  enabledSkills?: string[]
  enabledMcps?: string[]
  bash?: CustomAgentBashRules
  supportsOutputSchema?: boolean
}

export interface CustomAgentSaveRequest {
  id: string
  name: string
  description: string
  systemPrompt: string
  scope: 'global' | 'workspace'
  workspaceRoot?: string
  model?: string
  modelTier?: string
  workspaceScope?: 'readonly' | 'write' | ''
  maxSteps?: number | null
  allowedPaths?: string[]
  allowedTools?: string[]
  disallowedTools?: string[]
  enabledSkills?: string[]
  enabledMcps?: string[]
  bash?: CustomAgentBashRules | null
}

export interface McpServerConfig {
  name: string
  transport?: 'stdio' | 'sse' | 'http'
  command?: string
  args?: string[]
  url?: string
  env?: Record<string, string>
  enabled: boolean
  status?: 'unknown' | 'connected' | 'error'
  tools?: string[]
  error?: string
}

export interface McpTemplateParam {
  key: string
  label: string
  placeholder?: string
  required?: boolean
  secret?: boolean
  defaultValue?: string
  target?: 'env' | 'arg' | 'url'
}

export interface MarketplaceItem {
  id: string
  kind: 'mcp' | 'skill' | 'expert'
  name: string
  description: string
  author?: string
  version?: string
  installed?: boolean
  tags?: string[]
  payload?: unknown
  payloadJson?: string
  configSchema?: McpTemplateParam[]
  category?: string
}

export interface ExpertSeed {
  id: string
  category: string
  name: string
  description: string
  systemPrompt: string
  tags?: string[]
  recommendedSkills?: string[]
}

export interface AppUpdateAvailablePayload {
  currentVersion: string
  latestVersion: string
  downloadUrl: string
  sha512: string
  sizeBytes: number
  releaseDate?: string | null
  fileName?: string | null
}

export interface AppUpdateProgressPayload {
  version: string
  bytesDownloaded: number
  totalBytes: number
  percent: number
  stage: 'downloading' | 'verifying' | 'ready' | 'error' | string
  error?: string | null
}

export interface TurnUsageLog {
  id: string
  sessionId: string
  turnId: string
  messageId?: string | null
  stepIndex: number
  modelId: string
  promptTokens: number
  completionTokens: number
  cachedTokens: number
  durationMs: number
  tokPerSec: number
  estimatedCredits: number
  toolNames: string[]
  createdAt: string
}

export interface TurnUsageSummary {
  stepCount: number
  promptTokens: number
  completionTokens: number
  cachedTokens: number
  totalDurationMs: number
  estimatedCredits: number
}

export interface BillingTransaction {
  id: string
  amount: number
  balanceAfter: number
  txType: string
  modelId?: string | null
  promptTokens?: number | null
  completionTokens?: number | null
  referenceId?: string | null
  remark?: string | null
  createdAt: string
}

export interface BillingTransactionsPage {
  items: BillingTransaction[]
  total: number
}

export interface ModelStatusInfo {
  modelId: string
  displayName: string
  installed: boolean
  localDirectory: string
  estimatedSizeMb: number
  downloadUrl?: string
}

export interface ModelDownloadProgressPayload {
  modelId: string
  stage: 'downloading' | 'verifying' | 'extracting' | 'ready' | 'error' | string
  bytesDownloaded: number
  totalBytes: number
  percent: number
  localDirectory?: string
  error?: string
}

export interface VoiceStatus {
  modelInstalled: boolean
  isRecording: boolean
  modelDirectory: string
}

export interface VoicePartialPayload {
  text: string
  isSpeechDetected: boolean
}

export interface VoiceFinalPayload {
  text: string
  autoSend: boolean
}

export interface VoiceLevelPayload {
  level: number
}

export interface VoiceStatePayload {
  isRecording: boolean
  state: 'downloading' | 'listening' | 'idle' | 'error' | string
  message?: string
}

export interface OcrResult {
  text: string
  lines: Array<{ text: string; score: number }>
  durationMs: number
  usedOcr: boolean
}

export type MemoryCategory = 'preference' | 'fact' | 'project'

export interface MemoryItem {
  id: string
  category: MemoryCategory
  content: string
  workspaceId?: string | null
  createdAt: string
  updatedAt?: string
}

export interface KnowledgeDoc {
  id: string
  title: string
  path?: string
  snippet?: string
  indexedAt?: string
}

export interface AutomationRule {
  id: string
  name: string
  prompt: string
  schedule: string
  workspaceId?: string | null
  enabled: boolean
  lastRunAt?: string | null
  nextRunAt?: string | null
  createdAt?: string
}

export interface AutomationRun {
  id: string
  automationId: string
  status: 'running' | 'completed' | 'success' | 'error' | 'aborted'
  output?: string
  sessionId?: string | null
  startedAt: string
  finishedAt?: string | null
}

// --- Wave 3: Interactive Question, Browser Handoff, Quick Commands, Capability Packs ---

export interface UserQuestionOption {
  label: string
  value?: string | null
  description?: string | null
}

export interface UserQuestionItem {
  id: string
  title: string
  description?: string | null
  options?: UserQuestionOption[] | null
  allowMultiple?: boolean
  allowCustomInput?: boolean
}

export interface UserQuestionRequestPayload {
  requestId: string
  sessionId: string
  turnId: string
  questions: UserQuestionItem[]
}

export interface UserQuestionAnswerPayload {
  requestId: string
  cancelled?: boolean
  answers?: Record<string, string[]>
  customInputs?: Record<string, string>
  note?: string | null
}

export interface BrowserHandoffRequestPayload {
  requestId: string
  sessionId: string
  turnId: string
  reason: string
  instructions: string
  currentUrl?: string | null
}

export interface QuickCommandItemDto {
  id: string
  category: string
  subCategory: string
  title: string
  description: string
  prompt: string
  sourcePluginId: string
  slashCommand?: string | null
}

export interface CapabilityPackInfo {
  id: string
  name: string
  version: string
  description: string
  category: string
  author: string
  installed: boolean
  enabled: boolean
  isBuiltIn: boolean
  installDir?: string | null
  experts: string[]
  skills: string[]
  mcps: string[]
  quickCommandIds: string[]
  hasCommandHooks: boolean
  hooksTrusted: boolean
  trustWarning?: string | null
}

export interface PluginTrustHooksRequest {
  id: string
  sha256Hash?: string | null
}

export interface SandboxEgressBlockedPayload {
  sessionId: string
  host: string
  port: number
  method: string
  reason: string
  timestamp: string
}

export interface SandboxApproveEgressDomainRequest {
  host: string
  sessionId?: string | null
}

export interface SandboxStatusDto {
  isWindows: boolean
  sandboxSupported: boolean
  proxyRunning: boolean
  proxyListenEndpoint?: string | null
  defaultAllowedDomains: string[]
  sessionAllowedDomains: string[]
}

export interface EditorOpenResult {
  path: string
  relativePath: string
  content: string
  encoding: string
  hasBom: boolean
  eol: string
  mixedEolNormalized: boolean
  etag: string
  sizeBytes: number
  lastModifiedUtc: string
  language: string
}

export interface EditorSaveResult {
  path: string
  relativePath: string
  etag: string
  sizeBytes: number
  lastModifiedUtc: string
  encoding: string
  hasBom: boolean
  eol: string
  saved: boolean
}

export interface EditorStatItem {
  path: string
  exists: boolean
  etag?: string | null
  sizeBytes?: number | null
  lastModifiedUtc?: string | null
}

export interface EditorStatResult {
  items: EditorStatItem[]
}

export interface EditorDiffPreviewRequest {
  path: string
  snapshotId?: string | null
  grantToken?: string | null
}

export interface EditorDiffPreviewResult {
  path: string
  snapshotId: string
  originalContent: string
  currentContent: string
  unifiedDiff: string
  containsUserEdits: boolean
  binary: boolean
  encodingName: string
  baselineCreatedAtUtc?: string | null
  lastUserSaveAtUtc?: string | null
}

export interface WorkspaceTrustRequest {
  workspacePath: string
  trusted?: boolean
  note?: string | null
}

export interface WorkspaceTrustStatusDto {
  workspacePath: string
  canonicalPath: string
  isTrusted: boolean
  trustedAtUtc?: string | null
  reason?: string | null
}

export interface LspDidOpenRequest {
  path: string
  languageId?: string | null
  text: string
  version: number
}

export interface LspDidChangeRequest {
  path: string
  text: string
  version: number
  languageId?: string | null
}

export interface LspDidCloseRequest {
  path: string
}

export interface LspDocumentSyncResult {
  accepted: boolean
  documentOwner: string
  version: number
  diagnosticsPending: boolean
}

export interface LspDocumentCloseResult {
  closed: boolean
  documentOwner: string
}

export interface LspDiagnosticsRequest {
  path: string
  previousResultId?: string | null
}

export interface LspDiagnosticItemDto {
  startLine: number
  startCharacter: number
  endLine: number
  endCharacter: number
  severity: number
  message: string
  code?: string | null
  source?: string | null
}

export interface LspDiagnosticsSummaryDto {
  errorCount: number
  warningCount: number
  informationCount: number
  hintCount: number
}

export interface LspDiagnosticsResult {
  path: string
  freshness: string
  bufferDirty: boolean
  resultId?: string | null
  diagnostics: LspDiagnosticItemDto[]
  summary: LspDiagnosticsSummaryDto
  source: string
  workspacePath?: string | null
}

export interface LspPositionRequest {
  path: string
  line: number
  character: number
  expectedVersion?: number | null
  includeDeclaration?: boolean
}

export interface LspLocationItemDto {
  path: string
  startLine: number
  startCharacter: number
  endLine: number
  endCharacter: number
  preview?: string | null
}

export interface LspLocationsResult {
  locations: LspLocationItemDto[]
  source: string
  bufferDirty: boolean
}

export interface LspHoverResult {
  found: boolean
  markdown: string
  source: string
  bufferDirty: boolean
}

export interface LspSymbolsRequest {
  path?: string | null
  query?: string | null
}

export interface LspSymbolItemDto {
  name: string
  kind: string
  path: string
  startLine: number
  startCharacter: number
  endLine: number
  endCharacter: number
  containerName?: string | null
}

export interface LspSymbolsResult {
  symbols: LspSymbolItemDto[]
  source: string
}

export interface LspCompletionRequest {
  path: string
  line: number
  character: number
  expectedVersion?: number | null
}

export interface LspCompletionItemDto {
  label: string
  kind: number
  detail?: string | null
  insertText?: string | null
  documentation?: string | null
}

export interface LspCompletionResult {
  items: LspCompletionItemDto[]
  isIncomplete: boolean
  source: string
  documentVersion?: number | null
}

export interface LspWorkspaceStatusDto {
  workspacePath?: string | null
  workspaceTrusted: boolean
  activeLanguages: string[]
}

export type LspDiagnosticsUpdatedPayload = LspDiagnosticsResult

export interface TerminalCreateRequest {
  cwd?: string | null
  shell?: string | null
  cols?: number
  rows?: number
}

export interface TerminalSessionDto {
  sessionId: string
  shell: string
  cwd: string
  cols: number
  rows: number
  osc633Nonce: string
  createdAtUtc: string
  isRunning: boolean
  exitCode?: number | null
}

export interface TerminalListResult {
  sessions: TerminalSessionDto[]
}

export interface TerminalOutputEvent {
  sessionId: string
  data: string
}

export interface TerminalExitEvent {
  sessionId: string
  exitCode: number
}

export interface DragDropGrantItem {
  grantToken: string
  path: string
  fileName: string
  access: 'read_only' | 'write_once'
  expiresAt: string
}

export interface DragDropGrantsResult {
  grants: DragDropGrantItem[]
}

export interface ClipboardReadResult {
  allowed: boolean
  text?: string | null
  blockedReason?: string | null
}

export interface StartupPathEntry {
  path: string
  isDirectory: boolean
  isFile: boolean
  parentDirectory?: string | null
  name: string
}

export interface StartupPathsEventPayload {
  paths: string[]
  entries?: StartupPathEntry[]
}

export interface OAuthCallbackEventPayload {
  isAccepted: boolean
  kind?: string
  reason?: string
  authorizationCode?: string | null
  codeVerifier?: string | null
  state?: string | null
  errorCode?: string | null
}

export interface ContextMenuStatusResult {
  registered: boolean
  isLegacyWin11Submenu: boolean
  windows11Note: string
}
