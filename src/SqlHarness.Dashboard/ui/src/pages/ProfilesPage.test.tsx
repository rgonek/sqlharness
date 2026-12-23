import "@/test/page-layout"
import { fireEvent, screen, waitFor } from "@testing-library/react"
import userEvent from "@testing-library/user-event"
import { expect, test, vi } from "vitest"
import type { ProfileView, TargetDefinition } from "@/api/types"
import { renderApp, stubFetch } from "@/test/render"

const target = (patch: Partial<ProfileView> = {}): ProfileView => ({
  name: "dev/app", platform: "sqlserver", engine: "sqlserver", connection: "main", server: "host", database: "db", auth: "sql", sqlUser: "reader",
  passwordEnvVar: "PASS", sslMode: null, trustServerCertificate: false, tls: "verify", rootCertificate: null, vars: [],
  environment: "dev", protection: "open", can: ["query", "mutation"], maxQueryTimeoutSeconds: null, maxOperationSeconds: null, maxConcurrency: null,
  mutationMode: "never", mutationWriterKind: null, acknowledgeProductionYolo: false, configuredMode: null, effectiveMode: "never",
  modeSource: "global", writerConfigured: false, productionAcknowledgementRequired: false, inheritedMode: "never", inheritedWriterConfigured: false,
  editableTarget: { connection: "main", database: "db" }, ...patch,
})
const page = (...profiles: ProfileView[]) => ({ status: "valid", message: null, revision: "old", editingSupported: true, editingUnavailableReason: null, profiles })
type Put = { name: string; expectedRevision: string; target: TargetDefinition }
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } })

test("shows connection, protection and effective policy with the password variable name only", async () => {
  stubFetch({ "/api/profiles": { ...page(target({
    name: "uat/{country}", platform: "postgres", engine: "postgres", server: "pg.example", database: "app_{country}", passwordEnvVar: "PG_PASSWORD",
    tls: "verify-full", rootCertificate: "C:\\certs\\pg.crt", vars: [{ name: "country", rule: "pl|ro" }], environment: "uat", protection: "guarded",
    can: ["query", "snapshot"], maxQueryTimeoutSeconds: 30, mutationMode: "operator", mutationWriterKind: "sameAsReader",
  })), editingSupported: false } })
  renderApp("/profiles")

  expect(await screen.findByRole("heading", { name: "uat/{country}" })).toBeInTheDocument()
  expect(screen.getByText("app_{country}")).toBeInTheDocument()
  expect(screen.getByText("PG_PASSWORD")).toBeInTheDocument()
  expect(screen.getByText("pl|ro")).toBeInTheDocument()
  expect(screen.getByText("Verify full identity")).toBeInTheDocument()
  expect(screen.getByText("root: C:\\certs\\pg.crt")).toBeInTheDocument()
  expect(screen.getByText("uat", { selector: "[data-slot=badge]" })).toBeInTheDocument()
  expect(screen.getByText("guarded", { selector: "[data-slot=badge]" })).toBeInTheDocument()
  expect(screen.getByRole("region", { name: "Policy" })).toHaveTextContent("query, snapshot")
  expect(screen.getByRole("region", { name: "Policy" })).toHaveTextContent("30 s")
  expect(screen.getByRole("cell", { name: /Operator approval/ })).toBeInTheDocument()
  expect(screen.getByRole("cell", { name: /Same as reader/ })).toBeInTheDocument()
  expect(screen.queryByRole("button", { name: /edit/i })).not.toBeInTheDocument()
})

test("keeps unknown values readable and warns about YOLO", async () => {
  stubFetch({ "/api/profiles": page(target({ tls: "future-tls", mutationWriterKind: "future-writer", mutationMode: "yolo" })) })
  renderApp("/profiles")
  expect(await screen.findByText("future-tls")).toBeInTheDocument()
  expect(screen.getByText("future-writer")).toBeInTheDocument()
  expect(screen.getByRole("alert")).toHaveTextContent("YOLO DML runs without approval on dev")
})

test("saves the edited database without adding an empty policy", async () => {
  const user = userEvent.setup()
  const response = page(target())
  let body: Put | undefined
  stubFetch({ "/api/profiles": response, "PUT /api/profiles": (_url: URL, init?: RequestInit) => { body = JSON.parse(init!.body as string); return json(response) } })
  renderApp("/profiles")
  await user.click(await screen.findByRole("button", { name: "Edit" }))
  expect(screen.getByLabelText("Database or template")).toHaveFocus()
  expect(screen.getByLabelText("Mutation mode")).toHaveValue("inherit")
  expect(screen.queryByLabelText("Server")).not.toBeInTheDocument()
  fireEvent.change(screen.getByLabelText("Database or template"), { target: { value: "next" } })
  await user.click(screen.getByRole("button", { name: "Save" }))
  expect(await screen.findByText(/Target saved/)).toBeInTheDocument()
  expect(body).toEqual({ name: "dev/app", expectedRevision: "old", target: { connection: "main", database: "next" } })
})

test("edits rules, limits and mutations while keeping operation lists", async () => {
  const user = userEvent.setup()
  let body: Put | undefined
  stubFetch({
    "/api/profiles": page(target({
      name: "dev/{app}", vars: [{ name: "app", rule: "a|b" }], inheritedMode: "never",
      editableTarget: { connection: "main", database: "{app}", vars: { app: "a|b" }, policy: { deniedOperations: ["compare"], maxConcurrency: 2, mutations: { mode: "operator", writer: { sqlUser: "writer", passwordEnvVar: "WRITER_PASS", sameAsReader: false } } } },
    })),
    "PUT /api/profiles": (_url: URL, init?: RequestInit) => { body = JSON.parse(init!.body as string); return new Response("failed", { status: 500 }) },
  })
  renderApp("/profiles")
  await user.click(await screen.findByRole("button", { name: "Edit" }))
  fireEvent.change(screen.getByLabelText("Rule for app"), { target: { value: "a|b|c" } })
  fireEvent.change(screen.getByLabelText("Maximum SQL timeout (seconds)"), { target: { value: "20" } })
  fireEvent.change(screen.getByLabelText("Maximum concurrent operations"), { target: { value: "" } })
  expect(screen.getByLabelText("Writer SQL user")).toHaveValue("writer")
  await user.selectOptions(screen.getByLabelText("Writer"), "sameAsReader")
  expect(screen.queryByLabelText("Writer SQL user")).not.toBeInTheDocument()
  await user.selectOptions(screen.getByLabelText("Writer"), "separate")
  expect(screen.getByLabelText("Writer SQL user")).toHaveValue("writer")
  await user.selectOptions(screen.getByLabelText("Writer"), "sameAsReader")
  await user.click(screen.getByRole("button", { name: "Save" }))
  expect(await screen.findByRole("alert")).toHaveTextContent("500")
  expect(screen.getByLabelText("Rule for app")).toHaveValue("a|b|c")
  expect(body?.target).toEqual({
    connection: "main", database: "{app}", vars: { app: "a|b|c" },
    policy: { deniedOperations: ["compare"], maxQueryTimeoutSeconds: 20, mutations: { mode: "operator", writer: { sameAsReader: true }, acknowledgeProductionYolo: false } },
  })
})

test("shows field errors, including unknown fields", async () => {
  const user = userEvent.setup()
  stubFetch({ "/api/profiles": page(target()), "PUT /api/profiles": () => json({ errors: [
    { field: "database", message: "Database is required." }, { field: "policy", message: "Needs a writer." }, { field: "future", message: "Unexpected field error." },
  ] }, 400) })
  renderApp("/profiles")
  await user.click(await screen.findByRole("button", { name: "Edit" }))
  await user.selectOptions(screen.getByLabelText("Mutation mode"), "operator")
  expect(screen.getByText(/Mutations cannot run until/)).toBeInTheDocument()
  await user.click(screen.getByRole("button", { name: "Save" }))
  expect(await screen.findByText("Database is required.")).toBeInTheDocument()
  expect(screen.getByLabelText("Database or template")).toHaveAttribute("aria-invalid", "true")
  expect(screen.getByText("Needs a writer.")).toBeInTheDocument()
  expect(screen.getByRole("status", { name: "Other validation errors" })).toHaveTextContent("Unexpected field error.")
})

test("retains edits after a conflict and protects a dirty selection", async () => {
  const user = userEvent.setup()
  stubFetch({ "/api/profiles": page(target(), target({ name: "dev/other" })), "PUT /api/profiles": () => json({ error: "Targets changed; reload before saving." }, 409) })
  const { router } = renderApp("/profiles")
  await user.click(await screen.findByRole("button", { name: "Edit" }))
  fireEvent.change(screen.getByLabelText("Database or template"), { target: { value: "modified" } })
  const confirm = vi.fn().mockReturnValue(false)
  vi.stubGlobal("confirm", confirm)
  await user.click(screen.getByRole("button", { name: /other/ }))
  expect(confirm).toHaveBeenCalled()
  void router.navigate({ to: "/stats" })
  await waitFor(() => expect(confirm).toHaveBeenCalledTimes(2))
  expect(router.state.location.pathname).toBe("/profiles")
  await user.click(screen.getByRole("button", { name: "Save" }))
  expect(await screen.findByRole("alert")).toHaveTextContent("Targets changed")
  expect(screen.getByLabelText("Database or template")).toHaveValue("modified")
  confirm.mockReturnValue(true)
  await user.click(screen.getByRole("button", { name: "Cancel" }))
  expect(screen.queryByLabelText("Database or template")).not.toBeInTheDocument()
  vi.unstubAllGlobals()
})

test("explains when editing is unavailable", async () => {
  stubFetch({ "/api/profiles": { ...page(target()), editingSupported: false, editingUnavailableReason: "Editing is unavailable on this platform." } })
  renderApp("/profiles")
  expect(await screen.findByText("Editing is unavailable on this platform.")).toBeInTheDocument()
  expect(screen.queryByRole("button", { name: "Edit" })).not.toBeInTheDocument()
})

test("freezes editable controls while a save is pending", async () => {
  const user = userEvent.setup(); let resolve!: (response: Response) => void
  const response = page(target())
  stubFetch({ "/api/profiles": response, "PUT /api/profiles": () => new Promise<Response>(done => { resolve = done }) })
  renderApp("/profiles")
  await user.click(await screen.findByRole("button", { name: "Edit" }))
  await user.click(screen.getByRole("button", { name: "Save" }))
  expect(screen.getByLabelText("Database or template")).toBeDisabled()
  expect(screen.getByLabelText("Mutation mode")).toBeDisabled()
  expect(screen.getByLabelText("Search targets")).toBeDisabled()
  resolve(json(response))
  await waitFor(() => expect(screen.queryByLabelText("Database or template")).not.toBeInTheDocument())
})

test("preserves a dirty edit and its revision through refreshes and a conflict until explicit discard", async () => {
  const user = userEvent.setup()
  const response = page(target())
  let submitted: Put | undefined
  stubFetch({ "/api/profiles": response, "PUT /api/profiles": (_url: URL, init?: RequestInit) => { submitted = JSON.parse(init!.body as string); return json({ error: "Targets changed" }, 409) } })
  const { client } = renderApp("/profiles")
  await user.click(await screen.findByRole("button", { name: "Edit" }))
  fireEvent.change(screen.getByLabelText("Database or template"), { target: { value: "draft" } })
  for (const [result, notice] of [
    [{ ...page(target({ server: "other", editableTarget: { connection: "main", database: "remote" } })), revision: "new" }, /sqlserver · other/],
    [{ ...response, status: "missing", profiles: [], revision: null }, /No targets.json/],
    [{ ...response, status: "invalid", message: "invalid refresh", profiles: [], revision: null }, /invalid refresh/],
    [{ ...response, revision: "new", profiles: [] }, /No target matches/],
  ] as const) {
    client.setQueryData(["profiles"], result)
    expect(await screen.findByText(notice)).toBeInTheDocument()
    expect(screen.getByLabelText("Database or template")).toHaveValue("draft")
  }
  client.getQueryCache().find({ queryKey: ["profiles"] })!.setState({ error: new Error("refresh failed"), status: "error" })
  expect(await screen.findByText(/refresh failed/)).toBeInTheDocument()
  await user.click(screen.getByRole("button", { name: "Save" }))
  expect(await screen.findByText("Targets changed")).toHaveAttribute("role", "alert")
  expect(submitted?.expectedRevision).toBe("old")
  const confirm = vi.fn().mockReturnValue(false); vi.stubGlobal("confirm", confirm)
  await user.click(screen.getByRole("button", { name: "Cancel" }))
  expect(confirm).toHaveBeenCalled(); expect(screen.getByLabelText("Database or template")).toHaveValue("draft")
  confirm.mockReturnValue(true); await user.click(screen.getByRole("button", { name: "Cancel" }))
  expect(screen.queryByLabelText("Database or template")).not.toBeInTheDocument()
  vi.unstubAllGlobals()
})

test.each([[true, 0], [false, 1]])("returning to the inherited writer warns only when the environment has none (%s)", async (inheritedWriterConfigured, warnings) => {
  const own = { mode: "operator", writer: { sameAsReader: true } }
  stubFetch({ "/api/profiles": page(target({ writerConfigured: true, inheritedWriterConfigured, editableTarget: { connection: "main", database: "db", policy: { mutations: own } } })) })
  renderApp("/profiles")
  await userEvent.click(await screen.findByRole("button", { name: /edit/i }))

  await userEvent.selectOptions(screen.getByLabelText("Writer"), "inherit")

  expect(screen.queryAllByText(/Mutations cannot run until a writer is configured/)).toHaveLength(warnings)
})
