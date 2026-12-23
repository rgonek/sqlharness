import { useState } from "react"
import { FieldErrorsError } from "@/api/client"
import { useUpdateProfile } from "@/api/queries"
import type { ProfileView, TargetDefinition, TargetMutations, TargetPolicy } from "@/api/types"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Field, FieldError, FieldGroup, FieldLabel } from "@/components/ui/field"

type LimitKey = "maxQueryTimeoutSeconds" | "maxOperationSeconds" | "maxConcurrency"
const limits: { key: LimitKey; label: string }[] = [
  { key: "maxQueryTimeoutSeconds", label: "Maximum SQL timeout (seconds)" },
  { key: "maxOperationSeconds", label: "Maximum operation time (seconds)" },
  { key: "maxConcurrency", label: "Maximum concurrent operations" },
]
const renderedErrorFields = new Set(["database", "vars", "policy"])

/** Drops unset parts, so an entry that inherits everything stays free of an empty policy. */
function compactPolicy(policy: TargetPolicy): TargetPolicy | undefined {
  const { mutations, ...rest } = policy
  const writer = !mutations?.writer ? undefined : mutations.writer.sameAsReader
    ? { sameAsReader: true }
    : { sqlUser: mutations.writer.sqlUser ?? "", passwordEnvVar: mutations.writer.passwordEnvVar ?? "", sameAsReader: false }
  const compactMutations = mutations && (mutations.mode || writer || mutations.acknowledgeProductionYolo)
    ? { mode: mutations.mode ?? undefined, writer, acknowledgeProductionYolo: mutations.acknowledgeProductionYolo ?? false }
    : undefined
  const compact = Object.fromEntries(Object.entries({ ...rest, mutations: compactMutations }).filter(([, value]) => value !== undefined && value !== null))
  return Object.keys(compact).length ? compact : undefined
}

export function TargetEditForm({ profile, revision, onDirty, onCancel, onSaved, onPending }: { profile: ProfileView; revision: string; onDirty: (dirty: boolean) => void; onCancel: () => void; onSaved: () => void; onPending: (pending: boolean) => void }) {
  const [original] = useState(() => structuredClone(profile.editableTarget!))
  const [originalRevision] = useState(revision)
  const [draft, setDraft] = useState<TargetDefinition>(() => structuredClone(original))
  const [separateWriter, setSeparateWriter] = useState(() => ({ sqlUser: original.policy?.mutations?.writer?.sqlUser ?? "", passwordEnvVar: original.policy?.mutations?.writer?.passwordEnvVar ?? "" }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [error, setError] = useState("")
  const save = useUpdateProfile()
  const policy = draft.policy ?? {}
  const mode = policy.mutations?.mode?.toLowerCase() ?? "inherit"
  const writer = policy.mutations?.writer
  const writerKind = !writer ? "inherit" : writer.sameAsReader ? "sameAsReader" : "separate"
  const effective = mode === "inherit" ? profile.inheritedMode : mode
  const inheritsWriter = !original.policy?.mutations?.writer && profile.writerConfigured
  const change = (next: TargetDefinition) => { setDraft(next); onDirty(JSON.stringify(next) !== JSON.stringify(original)) }
  const changePolicy = (patch: Partial<TargetPolicy>) => change({ ...draft, policy: { ...policy, ...patch } })
  const changeMutations = (patch: TargetMutations) => changePolicy({ mutations: { ...policy.mutations, ...patch } })
  const changeWriter = (patch: Partial<typeof separateWriter>) => {
    const next = { ...separateWriter, ...patch }
    setSeparateWriter(next)
    changeMutations({ writer: { ...next, sameAsReader: false } })
  }
  const otherErrors = Object.entries(errors).filter(([field]) => !renderedErrorFields.has(field))

  async function submit(event: React.FormEvent) {
    event.preventDefault(); setError(""); setErrors({}); onPending(true)
    try {
      await save.mutateAsync({ name: profile.name, expectedRevision: originalRevision, target: { ...draft, policy: compactPolicy(policy) } })
      onDirty(false); onSaved()
    } catch (e) {
      if (e instanceof FieldErrorsError) setErrors(Object.fromEntries(e.errors.map(item => [item.field, item.message])))
      else setError(e instanceof Error ? e.message : "Could not save the target.")
    } finally { onPending(false) }
  }

  return <form onSubmit={submit} className="flex flex-col gap-4"><h3>Edit {profile.name}</h3>
    <p>The address, connection and environment are edited in targets.json, because each can affect other targets. Allowed operations are kept as they are.</p>
    <fieldset disabled={save.isPending}><FieldGroup>
      <Field data-invalid={!!errors.database}><FieldLabel htmlFor="target-database">Database or template</FieldLabel><Input autoFocus id="target-database" value={draft.database} aria-invalid={!!errors.database} aria-describedby={errors.database ? "error-database" : undefined} onChange={e => change({ ...draft, database: e.target.value })} />{errors.database && <FieldError id="error-database">{errors.database}</FieldError>}</Field>
      {Object.entries(draft.vars ?? {}).map(([name, rule]) => <Field key={name}><FieldLabel htmlFor={`target-var-${name}`}>Rule for {name}</FieldLabel><Input id={`target-var-${name}`} value={rule} onChange={e => change({ ...draft, vars: { ...draft.vars, [name]: e.target.value } })} /></Field>)}
      {errors.vars && <FieldError>{errors.vars}</FieldError>}
      {limits.map(({ key, label }) => <Field key={key}><FieldLabel htmlFor={`target-${key}`}>{label}</FieldLabel><Input id={`target-${key}`} type="number" min={1} placeholder="Inherit" value={policy[key] ?? ""} onChange={e => changePolicy({ [key]: e.target.value === "" ? undefined : Number(e.target.value) })} /></Field>)}
      <Field><FieldLabel htmlFor="target-mode">Mutation mode</FieldLabel><select id="target-mode" value={mode} onChange={e => changeMutations({ mode: e.target.value === "inherit" ? undefined : e.target.value })}><option value="inherit">Inherit ({profile.inheritedMode})</option><option value="never">Never</option><option value="operator">Operator approval</option><option value="yolo">YOLO</option></select></Field>
      <Field><FieldLabel htmlFor="target-writer">Writer</FieldLabel><select id="target-writer" value={writerKind} onChange={e => changeMutations({ writer: e.target.value === "inherit" ? undefined : e.target.value === "sameAsReader" ? { sameAsReader: true } : { ...separateWriter, sameAsReader: false } })}><option value="inherit">Inherit from environment</option><option value="sameAsReader">Same as reader</option><option value="separate">Separate writer</option></select></Field>
      {writerKind === "separate" && <><Field><FieldLabel htmlFor="writer-user">Writer SQL user</FieldLabel><Input id="writer-user" value={writer?.sqlUser ?? ""} onChange={e => changeWriter({ sqlUser: e.target.value })} /></Field><Field><FieldLabel htmlFor="writer-password">Writer password environment variable</FieldLabel><Input id="writer-password" value={writer?.passwordEnvVar ?? ""} onChange={e => changeWriter({ passwordEnvVar: e.target.value })} /></Field></>}
      {effective !== "never" && writerKind === "inherit" && !inheritsWriter && <p role="status">Mutations cannot run until a writer is configured here or on the environment.</p>}
      <p>YOLO skips operator approval only for DML. Schema, privilege and opaque changes still require approval.</p>
      <Field><label><input type="checkbox" checked={policy.mutations?.acknowledgeProductionYolo ?? false} onChange={e => changeMutations({ acknowledgeProductionYolo: e.target.checked })} /> Acknowledge production YOLO</label></Field>
      {errors.policy && <FieldError>{errors.policy}</FieldError>}
      {otherErrors.length > 0 && <div role="status" aria-label="Other validation errors"><p>Other validation errors:</p><ul>{otherErrors.map(([field, message]) => <li key={field}>{field}: {message}</li>)}</ul></div>}{error && <p role="alert">{error}</p>}
    </FieldGroup></fieldset><div className="flex gap-2"><Button type="submit" disabled={save.isPending}>Save</Button><Button type="button" variant="outline" onClick={onCancel} disabled={save.isPending}>Cancel</Button></div>
  </form>
}
