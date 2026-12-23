// Mirrors src/SqlHarness.Dashboard/DashboardModels.cs (JSON camelCase). Pinned by DashboardContractTests.
export type Page<T> = { items: T[]; nextCursor: number | null; matching?: boolean }

export type OperationStatus = "running" | "succeeded" | "failed" | "rejected" | "cancelled" | "abandoned"

export type WatchProgress = { polls: number; changedPolls: number; elapsedMs: number }

export type SessionRoot = { uri: string; name: string | null }

export type SessionSummary = {
  id: number
  sessionKey: string
  agentKind: string
  transport: string
  source: string
  clientName: string | null
  clientVersion: string | null
  mcpMode: string | null
  cwd: string | null
  firstSeen: string
  lastSeen: string
  operations: number
  failed: number
  rejected: number
  running: number
  abandoned: number
  clientTitle: string | null
  /** null = unknown (client lacks roots or has not answered); [] = client reported none. */
  roots: SessionRoot[] | null
  /** Negotiated MCP revision; null for CLI sessions and unrecorded rows. */
  protocolVersion: string | null
  title: string | null
  starred: boolean
  archived: boolean
  notePreview: string | null
  agentTitle: string | null
  hasCompare: boolean
  optimization: SessionOptimizationBadge[]
}

export type SessionOptimizationBadge = {
  subject: string
  change: string
  warning: boolean
  verdictBasis: string
}

export type OperationSummary = {
  id: number
  sessionId: number
  agentKind: string
  operation: string
  status: OperationStatus
  exitCode: number | null
  errorKind: string | null
  startedAt: string
  updatedAt: string
  finishedAt: string | null
  durationMs: number | null
  profile: string | null
  engine: string | null
  server: string | null
  database: string | null
  mutationRequested: boolean
  sqlPreview?: string | null
  sqlPreviewTruncated?: boolean
  sqlHash: string | null
  rowsReturned: number | null
  recordsAffected?: number | null
  dashboardEvidenceVersion?: number | null
  logicalReadsMedian: number | null
  hasSpill: boolean
  coldCache: boolean
  overGranted: boolean
  progress: WatchProgress | null
  /** Full error text; stored only with journal.storeSensitive. */
  errorMessage: string | null
  /** "client" | "shutdown" | "deadline" when errorKind is "cancelled"; otherwise null. */
  cancelReason: string | null
  /** Client-supplied model label from tools/call _meta (Codex); never verified. */
  agentModel: string | null
  agentReasoningEffort: string | null
  operationRef: string | null
  parentOperationRef: string | null
  dryRun: boolean
  agentModelSource: string | null
  subject: string | null
  versionPair: string | null
  readsBefore: number | null
  readsAfter: number | null
  safetyNotices: string[]
  agentLabelInitial: string | null
  agentLabel: string | null
  agentKeep: boolean
  ownerStarred: boolean
  ownerNote: string | null
  environment?: string | null
}
export type OperationAnnotation = { agentLabel: string | null; agentKeep: boolean; ownerStarred: boolean; ownerNote: string | null }
export type OperationAnnotationPatch = { starred?: boolean; note?: string | null }

/** Allowlisted, client-supplied labels from tools/call _meta; never verified, never content. */
export type AgentCall = {
  callId: string | null; model: string | null; reasoningEffort: string | null; sessionId: string | null
  turnId: string | null; turnTrigger: string | null; threadSource: string | null
  transcriptModel: string | null; transcriptReasoningEffort: string | null; conversationTitle: string | null
}

export type AgentConversation = { agentKind: string; conversationId: string; title: string | null; operations: number }

export type AgentSessionKey = {
  agentKind: string
  conversationId: string
}
export type AgentSessionChild = {
  session: SessionSummary
  exact: number
  inferred: number
  unassigned: number
}
export type AgentSessionSummary = {
  key: AgentSessionKey; title: string | null; conversationTitle: string | null; ownerTitle: string | null; notePreview: string | null
  starred: boolean; archived: boolean; exact: number; inferred: number; unassigned: number; lastSeen: string; children: AgentSessionChild[]
}
export type AgentSessionOperation = {
  operation: OperationSummary
  membership: "exact" | "inferred" | "unassigned"
}
export type AgentSessionDetail = {
  agentSession: AgentSessionSummary
  operations: AgentSessionOperation[]
  note?: string | null
}
export type AgentSessionAnnotation = { title: string | null; note: string | null; starred: boolean; archived: boolean }

export type CompareAttemptSummary = {
  operationId: number
  subject: string | null
  scope: string | null
  baselineHash: string | null
  candidateHash: string | null
  baselineVersion: string | null
  candidateVersion: string | null
  status: OperationStatus
  startedAt: string
  regression: Record<string, unknown> | null
  cases: Record<string, unknown>[] | null
  conditions: ConditionsModel | null
  summary: Record<string, unknown> | null
}

export type CompareSubjectSummary = {
  subject: string
  scopes: string[]
  latestWhole: CompareAttemptSummary | null
  latestCompletedWhole: CompareAttemptSummary | null
  startToLatestWhole: CompareAttemptSummary | null
  scopeVersions: CompareScopeVersions[]
  versionsFromRetainedHistory: boolean
}

export type CompareScopeVersions = {
  scope: string
  versions: CompareSqlVersion[]
}

export type OptimizationSection = { subjects: OptimizationSubject[]; unassigned: UnassignedCompare[]; versionLabelsProvisional?: boolean; versionLabelNote?: string | null }
export type OptimizationSubject = { subject: string; database: string; engine: string; groups: ConditionsGroup[] }
export type ConditionsGroup = {
  fingerprint: string; label: string; scopes: ScopeVersions[]; defaultA: string; defaultB: string | null
  subject: string | null; database: string | null
}
export type ScopeVersions = { scope: string; versions: OptimizationVersion[]; defaultA: string | null; defaultB: string | null }
export type OutcomeCounts = {
  resultsEquivalent: number; resultsDifferent: number; resultsUnavailable: number
  ioBetter: number; ioSame: number; ioWorse: number; ioUnavailable: number
  policyPass: number; policyFail: number; policyUnavailable: number
}
export type CaseOutcomeDetail = {
  id?: string; caseCount?: number
  caseKey: string; label: string; resultsEquivalent: boolean | null; ioOutcome: string
  policyVerdict: string | null; policyUnavailableReason: string | null; policyReasons: string[]
  readsBefore: number | null; readsAfter: number | null
  elapsedBeforeMs: number | null; elapsedAfterMs: number | null; cpuBeforeMs: number | null; cpuAfterMs: number | null
}
export type VersionCaseMetric = {
  caseKey: string; caseId: string; label: string; varyingFingerprint?: string | null
  logicalReads: number | null; scans: number | null; elapsedMs: number | null; cpuMs: number | null
}
export type CaseMetricAvailability = { status: string; reason: string | null; contributingCases: number; selectedCases: number }
export type ComparisonTableRow = {
  table: string; scansBefore: number | null; scansAfter: number | null; readsBefore: number | null; readsAfter: number | null; change: string
  dataLogicalReadsBefore?: number | null; dataLogicalReadsAfter?: number | null
  lobLogicalReadsBefore?: number | null; lobLogicalReadsAfter?: number | null
  pageServerReadsBefore?: number | null; pageServerReadsAfter?: number | null
  physicalReadsBefore?: number | null; physicalReadsAfter?: number | null
  readAheadReadsBefore?: number | null; readAheadReadsAfter?: number | null
  lobPhysicalReadsBefore?: number | null; lobPhysicalReadsAfter?: number | null
  lobReadAheadReadsBefore?: number | null; lobReadAheadReadsAfter?: number | null
}
export type OptimizationVersion = {
  outcomes?: OutcomeCounts | null; caseOutcomes?: CaseOutcomeDetail[]; metricCases?: VersionCaseMetric[]; cpuMedianMs?: number | null
  version: string; hash: string; logicalReadsSum: number | null; logicalReadsMean: number | null; scansSum: number | null
  caseTimings?: { id: string; varyingId?: string | null; elapsedMedianMs: number | null; cpuMedianMs: number | null }[]
  rowsReturnedSum?: number | null; rowsReturnedVaries?: boolean
  elapsedMedianMs: number | null; caseOutcome: string; measuredIn: number[]; latestOperationId: number; verdictBasis: string
}
export type UnassignedCompare = { operationId: number; startedAt: string; status: string }
export type OptimizationActionReference = { operationId: number; side: "baseline" | "candidate" | "measure"; caseIds: string[]; caseIdsByFingerprint?: Record<string, string> }
export type HiddenWork = { kind: string; name: string; executions: number | null; sharePercent: number | null }
export type MetricAvailability = { status: "available" | "unavailable"; reason: string | null; availableCases: number; totalCases: number; provenance?: string | null }
export type MetricAvailabilityPair = { before: MetricAvailability; after: MetricAvailability }
export type StatementRow = {
  availability?: Record<string, MetricAvailabilityPair> | null
  key: string; occurrence: number; text: string
  status: "shared" | "different-work" | "only-baseline" | "only-candidate" | "not-executed" | "measured" | string
  readsBefore: number | null; readsAfter: number | null; scansBefore: number | null; scansAfter: number | null
  executions: number | null; executionsBefore?: number | null; executionsAfter?: number | null; change: string; attribution: "confirmed" | "partial" | "unavailable" | string
  hiddenWork: HiddenWork[]; objects: { availability?: Record<string, MetricAvailabilityPair> | null; table: string; lobLogicalReadsBefore?: number | null; lobLogicalReadsAfter?: number | null; scansBefore: number | null; scansAfter: number | null; readsBefore: number | null; readsAfter: number | null; change: string }[]
  planHashBefore: string | null; planHashAfter: string | null; planLinkBefore: string | null; planLinkAfter: string | null
  cpuBeforeMs?: number | null; cpuAfterMs?: number | null; elapsedBeforeMs?: number | null; elapsedAfterMs?: number | null
  grantRequestedKbBefore?: number | null; grantRequestedKbAfter?: number | null
  grantGrantedKbBefore?: number | null; grantGrantedKbAfter?: number | null
  grantMaxUsedKbBefore?: number | null; grantMaxUsedKbAfter?: number | null
  hasSpillWarningBefore?: boolean | null; hasSpillWarningAfter?: boolean | null
  planRepetitionBefore?: number | null; planRepetitionAfter?: number | null
  udfElapsedMilliseconds: number | null
  metricAvailabilityBefore?: Record<string, CaseMetricAvailability>; metricAvailabilityAfter?: Record<string, CaseMetricAvailability>
}
export type NestedOutcomeCounts = {
  total: number; results: { equivalent: number; different: number; unavailable: number }
  io: { better: number; same: number; worse: number; unavailable: number }
  policy: { pass: number; fail: number; unavailable: number }
}
export type CaseOutcome = {
  id: string; label: string; resultsEquivalent: boolean | null; ioOutcome: string
  readsBefore: number | null; readsAfter: number | null; elapsedBeforeMs: number | null; elapsedAfterMs: number | null
  cpuBeforeMs: number | null; cpuAfterMs: number | null; policyVerdict: string | null; policyReasons: string[]; policyUnavailableReason: string | null
}
export type OptimizationComparison = {
  outcomes?: OutcomeCounts | null; caseOutcomes?: CaseOutcomeDetail[]
  a: string; b: string; basis: "MeasuredTogether" | "DifferentRunsSameConditions" | "ConditionsDiffer" | "SameSql" | "ApproximateAcrossConditions"
  groupA?: string | null; groupB?: string | null; groupLabelA?: string | null; groupLabelB?: string | null
  outcomeCounts?: NestedOutcomeCounts
  timingContributors?: { id: string; elapsedBeforeMs: number | null; elapsedAfterMs: number | null; cpuBeforeMs: number | null; cpuAfterMs: number | null }[]
  caseRows?: { caseKey: string; labelA: string; labelB: string; rowsA: number | null; rowsB: number | null; rowsAVaries: boolean; rowsBVaries: boolean }[]
  operationId: number | null; equivalenceLabel: string; cases: { id: string; label: string; outcome: string }[]
  selectedCase: string; aggregate: string; coverageLabel: string; statementMetricsUnavailableReason?: string | null
  versionLabelsProvisional?: boolean; versionLabelNote?: string | null
  mixed: { better: number; worse: number; worstCaseLabel: string; worstChangePercent: number } | null
  tables: ComparisonTableRow[]
  collapsed: { count: number; label: string } | null
  elapsed: { beforeMs: number | null; afterMs: number | null; policyVerdict: string | null; differentRun: boolean }
  tableIoUnavailable?: boolean; cpuBeforeMs?: number | null; cpuAfterMs?: number | null; scansBefore?: number | null; scansAfter?: number | null
  buffersBefore?: PostgresBuffers | null; buffersAfter?: PostgresBuffers | null
  beforeAction?: OptimizationActionReference | null; afterAction?: OptimizationActionReference | null
  verdictBasis?: "changed statements" | "whole batch"
  view?: "changed" | "whole" | "statements"
  wholeBatch?: { before: number | null; after: number | null; shared: number | null; label: string; sharedBefore: number | null; sharedAfter: number | null; changedBefore: number | null; changedAfter: number | null }
  statements?: StatementRow[]; fallbackNote?: string | null
  omittedStatementsBefore?: number; omittedStatementsAfter?: number
}

export type CompareSqlVersion = {
  version: string
  hash: string
}

export type SessionDetail = {
  session: SessionSummary; operations: OperationSummary[]; compareSubjects: CompareSubjectSummary[]; unassignedCompareCount: number; note: string | null
  conversations: AgentConversation[]
}

export type SqlVersionText = { hash: string; text: string | null; tooLarge: boolean }
export type ConditionsParameter = { name: string; effectiveType: string; value: unknown | null }
export type ConditionsCase = { id: string; index: number; label: string; setName: string | null; varying: ConditionsParameter[]; fingerprint: string }
export type ConditionsModel = {
  version: number; engine: string; server: string | null; database: string | null
  execution: { operation: string; sessionPolicy: string; setupBinding: string; warmup: number; repeat: number; timeoutSeconds: number; comparisonMode: string | null; compareNullability: boolean | null }
  setup: { hash: string; text: string | null } | null
  fixed: ConditionsParameter[]; cases: ConditionsCase[]; fingerprint: string; omitted: string[]
}
export type ReproScriptForm = "as-executed" | "local-variables"
export type ReproScript = { text: string | null; completeness: "Complete" | "ValuesMissing" | "Unavailable"; label: string }

export type SessionAnnotation = { title: string | null; note: string | null; starred: boolean; archived: boolean }

export type AnnotationPatch = Partial<{ title: string | null; note: string | null; starred: boolean; archived: boolean }>

export type Spread = { min: number; median: number; max: number }

export type TableIoRow = {
  table: string
  logicalReads: number
  scanCount: number | null
  scans: number | null
  physicalReads: number | null
  pageServerReads: number | null
  readAheadReads: number | null
  lobLogicalReads: number | null
  lobPhysicalReads: number | null
  lobReadAheadReads: number | null
  coldRuns: number
  totalLogicalReads: number
}

export type PlanLinkRow = { repetition: number; ordinal: number; hash: string; stored: boolean }

export type PlanOccurrenceManifest = {
  variant: string
  parameterSet: string | null
  caseId: string
  caseLabel: string
  repetition: number
  documentOrdinal: number
  statementIndex: number
  spanStart: number | null
  spanLength: number | null
  statementId: number | null
  statementCompId: number | null
  documentSha256: string | null
  shapeHash: string | null
  format: string | null
  matchKind: string
  omitted: boolean
  stored: boolean
}

export type OperationPlanManifest = { operationId: number; state: "stored" | "plans not stored"; occurrences: PlanOccurrenceManifest[] }

export type PlanGraphBuildError = { code: string; message: string }
export type PlanGraphObject = { database: string | null; schema: string | null; table: string | null; index: string | null; alias: string | null }
export type PlanGraphDefinedValue = { columns: PlanGraphColumnReference[]; expressions: string[] }
export type PlanGraphColumnReference = { database: string | null; schema: string | null; table: string | null; column: string | null; alias: string | null }
export type PlanGraphNode = {
  /** Stable graph path such as `0:0/1`; distinct from the engine's native node id. */
  id: string
  statementIndex: number
  showplanNodeId: number | null
  physicalOperator: string
  logicalOperator: string | null
  object: PlanGraphObject | null
  tableReferenceId: number | null
  predicates: string[]
  definedValues: PlanGraphDefinedValue[]
  estimatedRows: number | null
  actualRows: number | null
  executions: number | null
  costFraction: number | null
  warnings: string[]
}
export type PlanGraphEdge = { source: string; target: string; estimatedRows: number | null; actualRows: number | null; estimatedSizeBytes: number | null }
export type PlanGraphStatement = { index: number; statementId: number | null; statementCompId: number | null; rootNodeId: string }
export type PlanGraph = { engine: string; statements: PlanGraphStatement[]; nodes: PlanGraphNode[]; edges: PlanGraphEdge[] }
export type PlanGraphBuildResult = { engine: string; graph: PlanGraph | null; error: PlanGraphBuildError | null }

export type PlanGraphPropertyAttribute = { name: string; value: string }
export type PlanGraphPropertyNode = {
  name: string
  attributes: PlanGraphPropertyAttribute[]
  children: PlanGraphPropertyNode[]
  text: string | null
  isTruncationMarker: boolean
  omittedNodeCount: number
}
export type PlanGraphPropertyTree = { properties: PlanGraphPropertyNode[]; isTruncated: boolean; omittedNodeCount: number }
export type PlanGraphPropertyResult = { engine: string; nodeId: string; tree: PlanGraphPropertyTree | null; error: PlanGraphBuildError | null }

export type SourceMapState = "exact" | "inferred" | "ambiguous" | "none"
export type SourceMapLink = {
  nodeId: string | null
  spanStart: number | null
  spanLength: number | null
  kind: "statement" | "table_reference" | string
  state: SourceMapState
  rule: string
}
export type PlanSourceMapLink = { documentSha256: string; documentOrdinal: number; link: SourceMapLink }
export type PlanSourceMapOmission = { documentOrdinal: number; statementIndex: number; documentSha256: string | null; matchKind: string; omitted: boolean; stored: boolean }
export type PlanSourceMapError = { documentOrdinal: number; documentSha256: string | null; code: string; message: string }
export type PlanSourceMapResponse = {
  operationId: number
  state: "stored" | "plans not stored"
  engine: string | null
  variant: string | null
  parameterSet: string | null
  caseId: string | null
  caseLabel: string | null
  repetition: number | null
  executedText: string | null
  algorithmVersion: number | null
  links: PlanSourceMapLink[]
  omittedDocuments: PlanSourceMapOmission[]
  errors: PlanSourceMapError[]
}

export type PostgresBuffers = {
  sharedHit: number | null
  sharedRead: number | null
  sharedDirtied: number | null
  sharedWritten: number | null
  tempRead: number | null
  tempWritten: number | null
}

export type Wait = { waitType: string; averageWaitMs: number; averageWaitCount: number }

export type VariantDetail = {
  ordinal: number
  variant: string
  parameterSet: string | null
  matrixCell: number | null
  runs: number
  elapsedMs: Spread | null
  cpuMs: Spread | null
  logicalReads: Spread | null
  totalLogicalReadsMedian: number | null
  totalLogicalReadsLabel: string
  grantRequestedKb: number | null
  grantGrantedKb: number | null
  grantMaxUsedKb: number | null
  dop: number | null
  compileTimeMs: number | null
  compileCpuMs: number | null
  spillCount: number
  hasWarnings: boolean
  hasImplicitConversion: boolean
  missingIndexCount: number
  waits: Wait[] | null
  postgres: PostgresBuffers | null
  tableIo: TableIoRow[]
  plans: PlanLinkRow[]
  caseId: string
  caseLabel: string
}

export type MutationLifecycle = { requestId: string; state: string; status: string | null; verification: string | null; createdAt: string; decidedAt: string | null; finishedAt: string | null }

export type OperationDetail = {
  mutationRequestId?: string | null
  mutationRequest?: MutationLifecycle | null
  operation: OperationSummary
  session: SessionSummary
  vars: Record<string, string> | null
  candidateSqlHash: string | null
  sqlText: string | null
  candidateSqlText: string | null
  setupSqlText: string | null
  rawTokens: number | null
  emittedTokens: number | null
  rawBytes: number | null
  emittedBytes: number | null
  tokenEstimationMethod: string
  artifactDirectory: string | null
  summary: Record<string, unknown> | null
  variants: VariantDetail[]
  dimensions: { values: DimensionValueSummary[] }
  agent: AgentCall | null
  compareSubject: string | null
  compareScope: string | null
  baselineVersion: string | null
  candidateVersion: string | null
  compareRegression: Record<string, unknown> | null
  compareCases: Record<string, unknown>[] | null
  compareConditions: Record<string, unknown> | null
  phases: OperationPhaseSummary[]
  events?: OperationEventSummary[]
  conditions: ConditionsModel | null
  statements?: StatementRow[]
  omittedStatements?: number
  statementAttribution?: "confirmed" | "partial" | "unavailable" | string
}

export type OperationPhaseSummary = { phase: string; count: number; totalMs: number; maxMs: number }
export type OperationEventSummary = {
  offsetMs: number; phase: string; durationMs: number; outcome: string; errorNumber: number | null
  clientConnectionId: string | null; droppedCount: number | null
}

export type KeyCount = { key: string; count: number }
export type DayAgentCount = { day: string; agentKind: string; count: number }
export type SqlHashStat = { sqlHash: string; count: number; totalDurationMs: number; maxDurationMs: number; logicalReadsMedianSum?: number | null; logicalReadsAvailableOperations?: number; logicalReadsUnavailableOperations?: number; logicalReadsAvailableMetrics?: number; logicalReadsUnavailableMetrics?: number }
export type TableReadStat = { table: string; logicalReads: number; operations: number }
export type WaitStat = { waitType: string; totalWaitMs: number }
export type TargetStat = { profile: string | null; database: string | null; count: number; engine?: string | null; server?: string | null }
export type ProfileOperationCount = { profile: string | null; operations: number }
export type DimensionValueSummary = {
  name: string; value: string; isUnknown: boolean; source: string; operations: number | null; percentage: number | null
  totalDurationMs: number | null; durationAvailableOperations: number | null; durationUnavailableOperations: number | null
  failed: number | null; rejected: number | null
}
export type DimensionStat = { name: string; values: DimensionValueSummary[] }
export type DimensionAggregate = {
  operations: number; totalDurationMs: number | null; durationAvailableOperations: number
  durationUnavailableOperations: number; failed: number; rejected: number
}
export type DimensionMatrixCell = { row: DimensionValueSummary; column: DimensionValueSummary; metrics: DimensionAggregate }
export type DimensionMatrixStats = {
  rowDimension: string; columnDimension: string; cells: DimensionMatrixCell[]; totals: DimensionAggregate
}
export type ProfileDimensionStats = {
  profile: string | null; profileDefinitionAvailable: boolean; operations: number
  dimensions: DimensionStat[]; targets: TargetStat[]; targetCount: number; matrix: DimensionMatrixStats | null
}
export type WorkflowCost = {
  rootOperationRef: string | null
  outputBytes: number
  estimatedOutputTokens: number
  callCount: number
  tokenEstimationMethod: string
  accountingKind: "workflow-output" | "legacy-artifact-volume"
  coverage: { input: string; discovery: string; chat: string }
  comparison: WorkflowCostComparison | null
  dryRunCalls: number
  databaseExecutionCalls: number
}

export type WorkflowCostComparison = {
  baselineKind: "single-measured-execution-output"
  baselineBytes: number
  baselineEstimatedTokens: number
  outputOverheadBytes: number
  estimatedOutputTokenDelta: number | null
}

export type DashboardStats = {
  operationsPerDay: DayAgentCount[]
  statuses: KeyCount[]
  exitCodes: KeyCount[]
  operations: KeyCount[]
  topSqlByCount: SqlHashStat[]
  topSqlByDuration: SqlHashStat[]
  topSqlByLogicalReads?: SqlHashStat[]
  sessionCount?: number
  topTablesByLogicalReads: TableReadStat[]
  topWaits: WaitStat[]
  targets: TargetStat[]
  spillOperations: number
  coldCacheOperations: number
  profileOperations: ProfileOperationCount[]
  profileDimensions: ProfileDimensionStats
  workflowCosts: WorkflowCost[]
}

// Renderer-neutral comparison tree adapted from PlanGraph where legacy diff helpers still expect this shape.
export type PlanNode = {
  physicalOp: string
  logicalOp?: string
  objectName?: string
  indexName?: string
  estimatedRows?: number
  actualRows?: number
  executions?: number
  costFraction?: number
  predicate?: string
  warnings?: string[]
  children?: PlanNode[]
}
export type MissingIndex = {
  table: string
  equalityColumns: string[]
  inequalityColumns: string[]
  includeColumns: string[]
  impact: number
}
// PlanStatementJsonConverter writes the text as "sql" and omits "missingIndexes" when empty.
export type DistilledStatement = { sql?: string; root: PlanNode; missingIndexes?: MissingIndex[] }
export type DistilledPlan = { statements: DistilledStatement[] }

// Mirrors src/SqlHarness.Dashboard/DashboardSettings.cs (JSON camelCase).
export type JournalSettings = {
  enabled: boolean
  storeSensitive: boolean
  operationAnnotations: boolean
  retention: { enabled: boolean; maxAgeDays: number; maxSizeMb: number }
}
export type DashboardSettings = { autoStart: boolean; port: number; idleShutdownHours: number; safetyNotifications: boolean; agentTranscripts: { enabled: boolean } }
export type DiagnosticsSettings = { enabled: boolean }
export type MutationSettings = { defaultMode: "never" | "operator" | "yolo"; verification: string; approvalTimeoutSeconds: number }
export type ExecutionSettings = {
  defaultTimeoutSeconds: number
}
/** maxPerConnection 0 = unlimited. */
export type ConcurrencySettings = { maxPerConnection: number; queueSeconds: number }
export type Settings = { journal: JournalSettings; dashboard: DashboardSettings; compare: { requireContext: boolean }; diagnostics: DiagnosticsSettings; mutations: MutationSettings; connection: { timeoutSeconds: number }; execution: ExecutionSettings; concurrency: ConcurrencySettings }
export type SettingsFileStatus = "missing" | "valid" | "invalid"
export type SettingsResponse = { status: SettingsFileStatus; path: string; settings: Settings }
export type FieldError = { field: string; message: string }
export type TranscriptCoverage = { agentKind: string; transport: string; exact: number; inferred: number; unassigned: number }
export type TranscriptStatus = { enabled: boolean; matched: number; unmatched: number; readErrors: number; lastCycleAt: string | null; coverage?: TranscriptCoverage[] }

export type TargetMutations = { mode?: string | null; writer?: { sqlUser?: string | null; passwordEnvVar?: string | null; sameAsReader?: boolean } | null; acknowledgeProductionYolo?: boolean }
export type TargetPolicy = {
  mutations?: TargetMutations | null; maxQueryTimeoutSeconds?: number; maxOperationSeconds?: number; maxConcurrency?: number
  allowedOperations?: string[]; deniedOperations?: string[]
}
/** One entry of targets in targets.json. */
export type TargetDefinition = { connection: string; database: string; vars?: Record<string, string>; policy?: TargetPolicy }
export type ProfileVariable = { name: string; rule: string }
export type ProfileView = {
  name: string
  platform: string
  engine: string
  connection: string | null
  server: string
  database: string
  auth: string
  sqlUser: string | null
  passwordEnvVar: string | null
  sslMode: string | null
  trustServerCertificate: boolean
  tls: string
  rootCertificate: string | null
  vars: ProfileVariable[]
  environment: string | null
  protection: string
  can: string[]
  maxQueryTimeoutSeconds: number | null
  maxOperationSeconds: number | null
  maxConcurrency: number | null
  mutationMode: string
  mutationWriterKind: string | null
  acknowledgeProductionYolo: boolean
  configuredMode: string | null; effectiveMode: string; modeSource: string; writerConfigured: boolean; productionAcknowledgementRequired: boolean
  /** Mode in force when the target sets none: environment, protection class, then the global default. */
  inheritedMode: string
  /** The environment supplies a writer when the target names none. */
  inheritedWriterConfigured: boolean
  editableTarget: TargetDefinition | null
}
export type ProfilesResponse = { status: "missing" | "valid" | "invalid"; profiles: ProfileView[]; message: string | null; revision: string | null; editingSupported: boolean; editingUnavailableReason: string | null }

export type MutationRequestSummary = {
  id: number; requestId: string; sessionKey: string; profile: string; engine: string; server: string; database: string
  tier: string; mode: string; digest: string; sql: string | null; parametersJson: string | null; state: string; status: string | null
  verification: string | null; createdAt: string; decidedAt: string | null; finishedAt: string | null; environment: string | null
}

export type PricesInfo = { source: string; fetchedAt: string; origin: "embedded" | "refreshed" }
