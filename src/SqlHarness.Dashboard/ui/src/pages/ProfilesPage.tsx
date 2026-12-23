import { useState } from "react"
import { Link, useBlocker } from "@tanstack/react-router"
import { TargetEditForm } from "./TargetEditForm"
import { useProfiles } from "@/api/queries"
import { ErrorState } from "@/components/ErrorState"
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert"
import { Badge } from "@/components/ui/badge"
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { isViewString, useViewPreference } from "@/lib/viewPreferences"
import { Skeleton } from "@/components/ui/skeleton"
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table"

const tlsLabels: Record<string, [string, string]> = {
  optional: ["Optional", "Encryption is optional; the connection may be unencrypted."],
  disable: ["Disabled", "TLS is disabled."],
  "disable (legacy)": ["Disabled (legacy)", "TLS is disabled by the legacy trustServerCertificate setting."],
  allow: ["Allow TLS", "An unencrypted connection is tried first; TLS is allowed."],
  prefer: ["Prefer TLS", "TLS is preferred, with an unencrypted fallback."],
  require: ["Require TLS", "TLS encryption is required."],
  "require (legacy)": ["Require TLS (legacy)", "TLS is required by the legacy trustServerCertificate setting."],
  "verify-ca": ["Verify certificate authority", "TLS verifies the server certificate authority."],
  "verify-full": ["Verify full identity", "TLS verifies the certificate authority and server hostname."],
  verify: ["Verify certificate", "The server certificate is verified."],
  "trust server certificate": ["Trust server certificate", "The server certificate is trusted without verification."],
}
const modeLabels: Record<string, [string, string]> = {
  never: ["Never", "Persistent mutations are disabled."],
  operator: ["Operator approval", "Persistent mutations require operator approval through the assigned channel."],
  yolo: ["YOLO", "YOLO skips operator approval for DML; other mutation tiers still require approval."],
}
const writerLabels: Record<string, [string, string]> = {
  sameAsReader: ["Same as reader", "Uses the reader connection identity for mutations."],
  separate: ["Separate writer", "Uses the separately configured writer identity for mutations."],
}
function ExplainedValue({ value, labels }: { value: string; labels: Record<string, [string, string]> }) {
  const known = labels[value]
  return <><span>{known?.[0] ?? value}</span>{known && <p className="text-sm text-muted-foreground">{known[1]}</p>}</>
}

export function ProfilesPage() {
  const query = useProfiles()
  const [selected, setSelected] = useViewPreference<string | null>("profiles.selected", null, (value): value is string | null => value === null || isViewString(value))
  const [search, setSearch] = useViewPreference("profiles.search", "", isViewString)
  const [editing, setEditing] = useState<{ profile: NonNullable<typeof query.data>["profiles"][number]; revision: string } | null>(null)
  const [dirty, setDirty] = useState(false)
  const [saved, setSaved] = useState(false)
  const [saving, setSaving] = useState(false)
  useBlocker({ shouldBlockFn: () => saving || (dirty && !window.confirm("Discard unsaved target changes?")), enableBeforeUnload: saving || dirty })
  const discard = () => !dirty || window.confirm("Discard unsaved target changes?")
  const leaveEdit = () => { setEditing(null); setDirty(false) }
  if (query.error && !editing) return <ErrorState error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />
  if (query.isPending && !editing) return <Skeleton className="h-64 w-full" />
  const { status, profiles, message } = query.data ?? { status: "missing", profiles: [], message: null }
  const filtered = profiles.filter(profile => [profile.name, profile.server, profile.database].some(value => value.toLowerCase().includes(search.toLowerCase())))
  const profile = filtered.find(item => item.name === selected) ?? filtered[0]
  const connection = profile ? [
    ["Name", profile.connection ?? "—"], ["Platform", profile.platform], ["Server", profile.server], ["Database", profile.database],
    ["Authentication", profile.sqlUser ? `${profile.auth} (${profile.sqlUser})` : profile.auth],
    ["Password variable", profile.passwordEnvVar ?? "—"], ["TLS", profile.tls],
    ...(profile.rootCertificate ? [["Root certificate", `root: ${profile.rootCertificate}`]] : []),
  ] : []
  const policy = profile ? [
    ["Allowed operations", profile.can?.join(", ") || "none"],
    ["SQL timeout limit", profile.maxQueryTimeoutSeconds ? `${profile.maxQueryTimeoutSeconds} s` : "Process limit"],
    ["Operation limit", profile.maxOperationSeconds ? `${profile.maxOperationSeconds} s` : "Process limit"],
    ["Concurrency limit", profile.maxConcurrency ? String(profile.maxConcurrency) : "Global setting"],
  ] : []
  return <div className="profiles-layout">
    <aside className="flex min-w-0 flex-col gap-3" aria-label="Targets">
      <h2 className="text-sm font-medium">Targets</h2>
      <Input disabled={saving} aria-label="Search targets" placeholder="Search targets" value={search} onChange={event => { if (!editing || discard()) { leaveEdit(); setSearch(event.target.value) } }} />
      <div className="flex flex-col gap-1">{filtered.map(item => <Button disabled={saving} key={item.name} variant={profile?.name === item.name ? "secondary" : "ghost"} className="h-auto min-w-0 flex-col items-stretch gap-1 px-3 py-2 text-left" aria-pressed={profile?.name === item.name} onClick={() => { if (!editing || item.name === editing.profile.name || discard()) { if (item.name !== editing?.profile.name) leaveEdit(); setSelected(item.name) } }}>
        <span className="flex items-center justify-between gap-2"><span className="truncate">{item.name}</span><span className="text-muted-foreground">{item.environment ?? "—"}</span></span>
        <span className="truncate text-xs font-normal text-muted-foreground">{item.platform} · {item.server}</span>
      </Button>)}</div>
      {status === "valid" && !filtered.length && <p className="text-sm text-muted-foreground">No target matches.</p>}
    </aside>
    <div className="flex min-w-0 flex-col gap-5">
      <header className="flex flex-col gap-1"><h1>Targets</h1><p className="text-sm text-muted-foreground">Edit existing targets.json entries. Passwords stay in their environment variables and are never read.</p></header>
      {query.error && <ErrorState error={query.error} onRetry={() => void query.refetch()} retrying={query.isFetching} />}
      {status === "missing" && <p className="text-sm text-muted-foreground">No targets.json in the SQLHarness home.</p>}
      {status === "invalid" && <Alert variant="destructive"><AlertTitle>targets.json is invalid</AlertTitle><AlertDescription>{message}</AlertDescription></Alert>}
      {saved && <p role="status">Target saved. Running MCP servers use the new policy on their next call; a changed server, database or authentication needs a client reconnect.</p>}
      {status === "valid" && !query.data?.editingSupported && query.data?.editingUnavailableReason && <p>{query.data?.editingUnavailableReason}</p>}
      {editing && <TargetEditForm key={editing.profile.name} profile={editing.profile} revision={editing.revision} onDirty={setDirty} onPending={setSaving} onCancel={() => { if (discard()) leaveEdit() }} onSaved={() => { leaveEdit(); setSaved(true) }} />}
      {status === "valid" && profile && !editing && <>
        <header className="flex flex-col gap-2"><div className="flex flex-wrap items-center gap-3"><h2 className="min-w-0 max-w-full wrap-anywhere text-xl font-semibold">{profile.name}</h2><Badge variant="outline">{profile.environment ?? "no environment"}</Badge>{profile.protection && <Badge variant={profile.protection === "guarded" ? "destructive" : "secondary"}>{profile.protection}</Badge>}{query.data?.editingSupported && query.data?.revision && profile.editableTarget && <Button onClick={() => { setSaved(false); setEditing({ profile, revision: query.data!.revision! }) }}>Edit</Button>}<Link to="/stats" className="ml-auto text-sm underline">Usage overview →</Link></div><p className="break-all text-sm text-muted-foreground">{profile.platform} · {profile.server} / {profile.database}</p></header>
        <Card className="profile-section" role="region" aria-label="Connection"><CardHeader><CardTitle><h3>Connection</h3></CardTitle></CardHeader><CardContent className="flex flex-col gap-3"><Table><TableBody>{connection.map(([label,value]) => <TableRow key={label}><TableHead scope="row" className="w-40">{label}</TableHead><TableCell className="whitespace-normal break-all">{label === "TLS" ? <ExplainedValue value={value} labels={tlsLabels} /> : <>{value}{label === "Password variable" && profile.passwordEnvVar && <p className="text-sm text-muted-foreground">Environment variable name only; its value is not read.</p>}</>}</TableCell></TableRow>)}</TableBody></Table>{profile.database.includes("{") && <p className="text-xs text-muted-foreground">Database template · resolved per operation from variables</p>}</CardContent></Card>
        <Card className="profile-section" role="region" aria-label="Policy"><CardHeader><CardTitle><h3>Policy</h3></CardTitle></CardHeader><CardContent><Table><TableBody>{policy.map(([label, value]) => <TableRow key={label}><TableHead scope="row" className="w-40">{label}</TableHead><TableCell className="whitespace-normal wrap-anywhere">{value}</TableCell></TableRow>)}</TableBody></Table></CardContent></Card>
        <Card className="profile-section" role="region" aria-label="Mutations"><CardHeader><CardTitle><h3>Mutations</h3></CardTitle></CardHeader><CardContent className="flex flex-col gap-3"><Table><TableBody><TableRow><TableHead scope="row" className="w-40">Mode</TableHead><TableCell className="whitespace-normal wrap-anywhere"><ExplainedValue value={profile.mutationMode || "never"} labels={modeLabels} /></TableCell></TableRow><TableRow><TableHead scope="row">Policy source</TableHead><TableCell>{profile.configuredMode ?? "Inherited"} · effective {profile.effectiveMode ?? profile.mutationMode} · {profile.modeSource ?? "unknown"}</TableCell></TableRow><TableRow><TableHead scope="row">Writer</TableHead><TableCell className="whitespace-normal wrap-anywhere"><ExplainedValue value={profile.mutationWriterKind ?? "—"} labels={writerLabels} /></TableCell></TableRow></TableBody></Table>{profile.effectiveMode !== "never" && profile.writerConfigured === false && <p>Mutations cannot run until a writer is configured.</p>}{profile.productionAcknowledgementRequired && <p>Production YOLO requires acknowledgement before DML can execute.</p>}{profile.mutationMode === "yolo" && <Alert variant="destructive"><AlertTitle>YOLO DML runs without approval{profile.environment ? ` on ${profile.environment}` : ""}.</AlertTitle><AlertDescription>YOLO skips operator approval for DML; schema, privilege and opaque changes still require approval.</AlertDescription></Alert>}</CardContent></Card>
        <Card className="profile-section" role="region" aria-label="Variables"><CardHeader><CardTitle><h3>Variables</h3></CardTitle></CardHeader><CardContent className="flex flex-col gap-3">{profile.vars.length ? <Table><TableHeader><TableRow><TableHead>Name</TableHead><TableHead>Rule</TableHead></TableRow></TableHeader><TableBody>{profile.vars.map(variable => <TableRow key={variable.name}><TableCell className="font-mono">{variable.name}</TableCell><TableCell>{variable.rule}</TableCell></TableRow>)}</TableBody></Table> : <p className="text-sm text-muted-foreground">No variables. Operations on this target have no dimensions.</p>}</CardContent></Card>
      </>}
    </div>
  </div>
}
