import "@/test/page-layout"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react"
import userEvent from "@testing-library/user-event"
import { expect, test, vi } from "vitest"
import type { DimensionValueSummary } from "@/api/types"
import { stats } from "@/test/fixtures"
import { renderApp, stubFetch } from "@/test/render"
import { queryKeys } from "@/api/queries"
import { Matrix } from "./ProfileDimensionsPanel"
import { ProfileDimensionsPanel } from "./ProfileDimensionsPanel"
import { StatsPage } from "./StatsPage"

test("shows KPIs, charts and top lists, and switches range", async () => {
  const calls = stubFetch({ "/api/stats": stats(), "/api/profiles": profilesResponse() })
  renderApp("/stats")

  expect(await screen.findByRole("heading", { name: "Usage" })).toBeInTheDocument()
  expect(await screen.findByText("Estimated workflow output tokens")).toBeInTheDocument()
  expect(screen.queryByText("Detailed usage and workflow accounting")).not.toBeInTheDocument()
  expect(screen.queryByText("Workflow output cost")).not.toBeInTheDocument()
  expect(screen.queryByText("Operations per day (UTC)")).not.toBeInTheDocument()
  expect(screen.getByText("bbbbbbbbbbbb")).toBeInTheDocument()
  expect(screen.getByRole("cell", { name: "Orders" })).toBeInTheDocument()
  expect(screen.getByRole("cell", { name: "PAGEIOLATCH_SH" })).toBeInTheDocument()

  await userEvent.click(screen.getByRole("tab", { name: "All time" }))
  await screen.findByText("Estimated workflow output tokens")
  expect(calls.some(call => call.startsWith("/api/stats?") && !call.includes("from="))).toBe(true)
  expect(calls.some(call => call.startsWith("/api/stats?from="))).toBe(true)
})

test("reads ordering uses server-ranked groups and preserves missing versus zero", async () => {
  stubFetch({ "/api/stats": stats({ topSqlByLogicalReads: [
    { sqlHash: "readsonly", count: 2, totalDurationMs: 3, maxDurationMs: 2, logicalReadsMedianSum: 0, logicalReadsAvailableOperations: 1, logicalReadsAvailableMetrics: 1, logicalReadsUnavailableMetrics: 1 },
    { sqlHash: "missing", count: 1, totalDurationMs: 1, maxDurationMs: 1 },
  ] }), "/api/profiles": profilesResponse() })
  renderApp("/stats")
  await screen.findByRole("region", { name: "Top SQL" })
  await userEvent.click(screen.getByRole("radio", { name: "Logical reads" }))
  const region = screen.getByRole("region", { name: "Top SQL" })
  expect(within(region).getByText("readsonly")).toBeInTheDocument()
  expect(within(region).getByText("1/2 ops · 1 recorded metrics · 1 missing metrics")).toBeInTheDocument()
  expect(within(region).getByText("Unavailable")).toBeInTheDocument()
  expect(within(region).queryByText("aaaaaaaaaaaa")).not.toBeInTheDocument()
})

test("no-profile activity has a distinct scope and drills down without a profile filter", async () => {
  const requests: URL[] = []
  const calls = stubFetch({
    "/api/stats": (url: URL) => {
      if (url.searchParams.get("unprofiled") !== "true") return jsonResponse(stats({ profileOperations: [{ profile: "app", operations: 1 }] }))
      requests.push(url)
      const literalUnknown = dimensionValue("region", "Unknown", 1, 10)
      const api = dimensionValue("component", "api", 1, 10)
      const response = stats({ profileOperations: [{ profile: null, operations: 1 }],
        profileDimensions: {
          profile: null, profileDefinitionAvailable: false, operations: 1,
          dimensions: [{ name: "region", values: [literalUnknown] }, { name: "component", values: [api] }],
          targets: [{ profile: null, database: "db", engine: "postgres", server: "local", count: 1 }],
          targetCount: 1,
          matrix: { rowDimension: "region", columnDimension: "component",
            cells: [{ row: literalUnknown, column: api, metrics: matrixMetrics(1, 10) }], totals: matrixMetrics(1, 10) },
        } })
      return jsonResponse(response)
    },
    "/api/profiles": profilesResponse(),
    "/api/operations": (url: URL) => {
      calls.push(url.pathname + url.search)
      return jsonResponse({ items: [], nextCursor: null })
    },
  })
  renderApp("/stats")

  const profile = await screen.findByRole("combobox", { name: "Statistics profile" })
  await waitFor(() => expect(profile).toHaveTextContent("app"))
  await userEvent.click(profile)
  await userEvent.click(screen.getByRole("option", { name: /^No profile$/ }))
  expect(profile).toHaveTextContent("No profile")
  expect(await screen.findByText(/No profile · database template: definition unavailable/)).toBeInTheDocument()
  expect(await screen.findByRole("button", { name: /region Unknown, component api: 1/ })).toBeInTheDocument()
  expect(screen.getByRole("cell", { name: "postgres" })).toBeInTheDocument()
  await userEvent.click(screen.getByRole("button", { name: /region Unknown, component api: 1/ }))
  expect(await screen.findByText("Filtered operation history")).toBeInTheDocument()
  const drilldown = new URL(`http://local${calls.find(call => call.startsWith("/api/operations?"))}`)
  expect(drilldown.searchParams.get("unprofiled")).toBe("true")
  expect(drilldown.searchParams.has("profile")).toBe(false)
  expect(JSON.parse(drilldown.searchParams.get("dimensions") ?? "{}")).toEqual({ region: "Unknown", component: "api" })
  expect(requests[0].searchParams.get("unprofiled")).toBe("true")
})

test("distinguishes empty activity from incomplete estimate coverage", async () => {
  stubFetch({ "/api/stats": stats({ operations: [], statuses: [], profileOperations: [], workflowCosts: [] }),
    "/api/profiles": profilesResponse() })
  renderApp("/stats")
  expect(await screen.findByText("No retained workflow-output accounting")).toBeInTheDocument()
})

test("selects a profile and shows filtered, searchable dimension matrix totals", async () => {
  const originalWarn = console.warn
  vi.spyOn(console, "warn").mockImplementation((...args: unknown[]) => {
    if (!String(args[0]).startsWith("The width(0) and height(0) of chart")) originalWarn(...args)
  })
  const calls = stubFetch({
    "/api/stats": (url: URL) => jsonResponse(filteredProfileStats(url)),
    "/api/profiles": profilesResponse(),
  })
  renderApp("/stats")

  const profile = await screen.findByRole("combobox", { name: "Statistics profile" })
  expect(await screen.findByText(/database template: \{project\}\.\{component\}/)).toBeInTheDocument()
  expect(profile).toHaveTextContent("app")
  expect(await screen.findByRole("button", { name: /component api, project alpha: 2/ })).toBeInTheDocument()
  expect(screen.getByText(/Full-scope total: 3 \(3 operations\)/)).toBeInTheDocument()

  setMatrixSearch("beta")
  expect(screen.getByText(/Visible total: 1 \(1 operations\)/)).toBeInTheDocument()
  expect(screen.getByText(/Full-scope total: 3 \(3 operations\)/)).toBeInTheDocument()

  const projectFilter = screen.getByRole("combobox", { name: "project" })
  await userEvent.click(projectFilter)
  await userEvent.click(await screen.findByRole("option", { name: "alpha" }))
  expect(await screen.findByText("Active filters:")).toBeInTheDocument()
  expect(calls.some(call => call.includes("dimensions=%7B%22project%22%3A%22alpha%22%7D"))).toBe(true)
  await waitFor(() => expect(screen.queryByRole("button", { name: "Filter component to web" })).not.toBeInTheDocument())
  await userEvent.click(projectFilter)
  await userEvent.click(await screen.findByRole("option", { name: "beta" }))
  expect(calls.some(call => call.includes("dimensions=%7B%22project%22%3A%22beta%22%7D"))).toBe(true)

  await userEvent.click(profile)
  await userEvent.click(screen.getByRole("option", { name: /^solo$/ }))
  expect(await screen.findByRole("heading", { name: "Breakdown" })).toBeInTheDocument()
  expect(profile).toHaveTextContent("solo")
  await userEvent.click(screen.getByRole("tab", { name: "All time" }))
  await screen.findByRole("heading", { name: "Breakdown" })
  expect(profile).toHaveTextContent("solo")

  await userEvent.click(profile)
  await userEvent.click(screen.getByRole("option", { name: /^empty$/ }))
  expect(profile).toHaveTextContent("empty")
  expect(await screen.findByText("This profile has no configured or recorded dimensions.")).toBeInTheDocument()
  expect(screen.getByRole("heading", { name: "Databases in this scope" })).toBeInTheDocument()
})

test("labels the bounded physical-target list with its full filtered count", async () => {
  const response = stats()
  response.profileDimensions.targets = Array.from({ length: 20 }, (_, index) => ({
    profile: "local", database: `db-${index}`, count: 1, engine: "sqlserver", server: `server-${index}`,
  }))
  response.profileDimensions.targetCount = 23
  stubFetch({ "/api/stats": response, "/api/profiles": profilesResponse() })
  renderApp("/stats")

  expect(await screen.findByText("Showing 20 of 23 matching physical targets (top 20 limit).")).toBeInTheDocument()
  const databaseTable = within(screen.getByRole("region", { name: "Filtered databases" }))
  expect(databaseTable.getAllByRole("row")).toHaveLength(21)
  expect(databaseTable.getByRole("cell", { name: "db-19" })).toBeInTheDocument()
  expect(databaseTable.queryByRole("cell", { name: "db-20" })).not.toBeInTheDocument()
})

test("switching from a profile named unprofiled to no-profile resets matrix controls", async () => {
  const calls = stubFetch({
    "/api/stats": (url: URL) => {
      const unprofiled = url.searchParams.get("unprofiled") === "true"
      const values = Array.from({ length: 26 }, (_, index) => dimensionValue(
        unprofiled ? "region" : "project", `${unprofiled ? "scope" : "profile"}-value-${index}`, 1, 10))
      const column = dimensionValue("component", "api", values.length, values.length * 10)
      const response = stats({
        profileOperations: [{ profile: "unprofiled", operations: values.length }, { profile: null, operations: values.length }],
        profileDimensions: {
          profile: unprofiled ? null : "unprofiled", profileDefinitionAvailable: !unprofiled, operations: values.length,
          dimensions: [{ name: unprofiled ? "region" : "project", values }, { name: "component", values: [column] }],
          targets: [{ profile: unprofiled ? null : "unprofiled", database: "db", engine: "sqlserver", server: "srv", count: values.length }],
          targetCount: 1,
          matrix: {
            rowDimension: unprofiled ? "region" : "project", columnDimension: "component",
            cells: values.map(value => ({ row: value, column, metrics: matrixMetrics(1, 10) })),
            totals: matrixMetrics(values.length, values.length * 10),
          },
        },
      })
      return jsonResponse(response)
    },
    "/api/profiles": {
      status: "valid", message: null, profiles: [{
        name: "unprofiled", engine: "sqlserver", server: "srv", database: "db", auth: "sql", sqlUser: null,
        passwordEnvVar: null, sslMode: null, trustServerCertificate: false, tls: "verify", rootCertificate: null,
        vars: [{ name: "project", rule: ".*" }, { name: "component", rule: ".*" }],
      }],
    },
  })
  renderApp("/stats")

  const profile = await screen.findByRole("combobox", { name: "Statistics profile" })
  await screen.findByText(/Showing 25 of 26 row values/)
  expect(profile).toHaveTextContent("unprofiled")
  await userEvent.click(screen.getByRole("combobox", { name: "Metric" }))
  await userEvent.click(await screen.findByRole("option", { name: "Failed operations" }))
  setMatrixSearch("profile-value-25")
  await userEvent.click(screen.getByRole("combobox", { name: "Display limit per axis" }))
  await userEvent.click(await screen.findByRole("option", { name: "10" }))

  await userEvent.click(profile)
  await userEvent.click(screen.getByRole("option", { name: /^No profile$/ }))

  await waitFor(() => expect(profile).toHaveTextContent("No profile"))
  await waitFor(() => expect(calls.some(call => call.startsWith("/api/stats?") && call.includes("unprofiled=true"))).toBe(true))
  expect(await screen.findByRole("combobox", { name: "region" })).toBeInTheDocument()
  expect(screen.getByRole("combobox", { name: "Metric" })).toHaveTextContent("Operations")
  expect(screen.getByRole("textbox", { name: "Search row and column values" })).toHaveValue("")
  expect(screen.getByRole("combobox", { name: "Display limit per axis" })).toHaveTextContent("25")
  expect(screen.getByText(/Showing 25 of 26 row values/)).toBeInTheDocument()
})

test("dimension disclosures start open and retain choices as dimensions are added or removed", async () => {
  const window = { from: "2026-10-01T00:00:00.000Z", to: "2026-10-08T00:00:00.000Z" }
  const initial = [
    { name: "component", values: [dimensionValue("component", "api", 2, 30)] },
    { name: "project", values: [dimensionValue("project", "alpha", 2, 30)] },
    { name: "region", values: [dimensionValue("region", "west", 2, 20)] },
  ]
  const alternate = [
    { name: "project", values: [dimensionValue("project", "alpha", 2, 30)] },
    { name: "region", values: [dimensionValue("region", "west", 2, 20)] },
    { name: "service", values: [dimensionValue("service", "catalog", 1, 10)] },
  ]
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  const emptyScope = { ...stats(), profileDimensions: null }
  client.setQueryData(queryKeys.stats("7d", window, "app", {}, "component", "project", false), emptyScope)
  client.setQueryData(queryKeys.stats("7d", window, "app", {}, "project", "region", false), emptyScope)
  const props = (dimensions: typeof initial) => <ProfileDimensionsPanel range="7d" window={window} unprofiled={false}
    profile="app" profileName="app" databaseTemplate={undefined} profileDefinitionAvailable dimensions={dimensions} targets={[]}
    dimensionFilters={{}} onDimensionFiltersChange={vi.fn()} axisChoice={null} onAxisChoiceChange={vi.fn()} />
  const view = render(<QueryClientProvider client={client}>{props(initial)}</QueryClientProvider>)

  const component = screen.getByRole("button", { name: "component: 1 values" })
  const project = screen.getByRole("button", { name: "project: 1 values" })
  const region = screen.getByRole("button", { name: "region: 1 values" })
  expect(component).toHaveAttribute("aria-expanded", "true")
  expect(project).toHaveAttribute("aria-expanded", "true")
  expect(region).toHaveAttribute("aria-expanded", "true")
  await userEvent.click(project)
  await userEvent.click(region)
  expect(screen.queryByRole("button", { name: "Filter project to alpha" })).not.toBeInTheDocument()
  view.rerender(<QueryClientProvider client={client}>{props(alternate)}</QueryClientProvider>)
  expect(screen.getByRole("button", { name: "service: 1 values" })).toHaveAttribute("aria-expanded", "true")
  expect(screen.getByRole("button", { name: "project: 1 values" })).toHaveAttribute("aria-expanded", "false")
  expect(screen.getByRole("button", { name: "region: 1 values" })).toHaveAttribute("aria-expanded", "false")
  await userEvent.click(screen.getByRole("button", { name: "service: 1 values" }))
  view.rerender(<QueryClientProvider client={client}>{props(initial)}</QueryClientProvider>)
  expect(screen.getByRole("button", { name: "component: 1 values" })).toHaveAttribute("aria-expanded", "true")
  expect(screen.getByRole("button", { name: "project: 1 values" })).toHaveAttribute("aria-expanded", "false")
  expect(screen.getByRole("button", { name: "region: 1 values" })).toHaveAttribute("aria-expanded", "false")
})

test("marks search-hidden cross-intersections and excludes them from visible totals", async () => {
  const matchRow = dimensionValue("row", "match-row", 1, 10)
  const beta = dimensionValue("row", "beta", 2, 20)
  const alpha = dimensionValue("column", "alpha", 4, 40)
  const matchColumn = dimensionValue("column", "match-column", 2, 20)
  const cells = [
    { row: matchRow, column: alpha, metrics: matrixMetrics(1, 10) },
    { row: beta, column: matchColumn, metrics: matrixMetrics(2, 20) },
    { row: beta, column: alpha, metrics: matrixMetrics(3, 30) },
  ]
  render(<Matrix cells={cells} totals={matrixMetrics(6, 60)} rowName="row" columnName="column"
    metric="operations" profile="app" range="7d" window={{ from: "2026-10-01T00:00:00.000Z", to: "2026-10-08T00:00:00.000Z" }}
    unprofiled={false} filters={{}} />)

  setMatrixSearch("match")

  expect(screen.getByLabelText("Operations hidden by matrix search")).toBeInTheDocument()
  expect(screen.getByText(/Visible total: 3 \(3 operations\)/)).toBeInTheDocument()
  expect(screen.getByText(/Full-scope total: 6 \(6 operations\)/)).toBeInTheDocument()
})

test("preserves a non-axis filter in cell scope across a time-range change", async () => {
  const calls = stubFetch({ "/api/stats": (url: URL) => jsonResponse(filteredProfileStats(url)), "/api/profiles": profilesResponse() })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
  const onCellSelect = vi.fn()
  render(<QueryClientProvider client={client}><StatsPage onDimensionCellSelect={onCellSelect} /></QueryClientProvider>)

  const profile = await screen.findByRole("combobox", { name: "Statistics profile" })
  expect(await screen.findByRole("combobox", { name: "region" })).toBeInTheDocument()
  await userEvent.click(screen.getByRole("combobox", { name: "region" }))
  await userEvent.click(await screen.findByRole("option", { name: "west" }))
  const matrixCell = await screen.findByRole("button", { name: /component api, project alpha:/ })
  await userEvent.click(matrixCell)
  const firstScopedUrl = new URL(`http://local${calls.find(call => call.startsWith("/api/stats?") && call.includes("profile=app"))}`)
  expect(onCellSelect).toHaveBeenLastCalledWith({ profile: "app", unprofiled: false, range: "7d",
    from: firstScopedUrl.searchParams.get("from") ?? undefined, to: firstScopedUrl.searchParams.get("to") ?? undefined,
    dimensions: { region: "west", component: "api", project: "alpha" } })
  expect(calls.some(call => call.includes("dimensions=%7B%22region%22%3A%22west%22%7D")
    && call.includes("rowDimension=component") && call.includes("columnDimension=project"))).toBe(true)

  await userEvent.click(screen.getByRole("tab", { name: "All time" }))
  await waitFor(() => expect(profile).toHaveTextContent("app"))
  await waitFor(() => expect(screen.getByRole("combobox", { name: "region" })).toHaveTextContent("west"))
  await userEvent.click(await screen.findByRole("button", { name: /component api, project alpha:/ }))
  const latestScopedUrl = new URL(`http://local${calls.filter(call => call.startsWith("/api/stats?") && call.includes("profile=app")).at(-1)}`)
  expect(onCellSelect).toHaveBeenLastCalledWith({ profile: "app", unprofiled: false, range: "all",
    from: latestScopedUrl.searchParams.get("from") ?? undefined, to: latestScopedUrl.searchParams.get("to") ?? undefined,
    dimensions: { region: "west", component: "api", project: "alpha" } })
  expect(calls.some(call => !call.includes("from=") && call.includes("dimensions=%7B%22region%22%3A%22west%22%7D")
    && call.includes("rowDimension=component") && call.includes("columnDimension=project"))).toBe(true)
})

test("dimension filter keeps All, missing, empty and ordinary values distinct in requests", async () => {
  const calls = stubFetch({ "/api/stats": (url: URL) => jsonResponse(filteredProfileStats(url)) })
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 0 } } })
  const window = { from: "2026-10-01T00:00:00.000Z", to: "2026-10-08T00:00:00.000Z" }
  const scope = profileStats("app").profileDimensions
  let filters: Record<string, string | null> = {}
  let view: ReturnType<typeof render> | undefined
  const onFiltersChange = vi.fn((next: Record<string, string | null>) => {
    filters = next
    view?.rerender(<QueryClientProvider client={client}><ProfileDimensionsPanel range="7d" window={window} unprofiled={false}
      profile="app" profileName="app" databaseTemplate={undefined} profileDefinitionAvailable dimensions={scope.dimensions} targets={scope.targets}
      dimensionFilters={filters} onDimensionFiltersChange={onFiltersChange} axisChoice={null} onAxisChoiceChange={vi.fn()} /></QueryClientProvider>)
  })
  view = render(<QueryClientProvider client={client}><ProfileDimensionsPanel range="7d" window={window} unprofiled={false}
    profile="app" profileName="app" databaseTemplate={undefined} profileDefinitionAvailable dimensions={scope.dimensions} targets={scope.targets}
    dimensionFilters={filters} onDimensionFiltersChange={onFiltersChange} axisChoice={null} onAxisChoiceChange={vi.fn()} /></QueryClientProvider>)
  const region = screen.getByRole("combobox", { name: "region" })

  await userEvent.click(region)
  await userEvent.click(await screen.findByRole("option", { name: "east" }))
  expect(onFiltersChange).toHaveBeenLastCalledWith({ region: "east" })
  await waitFor(() => expect(calls.some(call => call.includes('dimensions=%7B%22region%22%3A%22east%22%7D'))).toBe(true))

  await userEvent.click(region)
  await userEvent.click(await screen.findByRole("option", { name: "Unknown (missing)" }))
  expect(onFiltersChange).toHaveBeenLastCalledWith({ region: null })
  await waitFor(() => expect(calls.some(call => call.includes('dimensions=%7B%22region%22%3Anull%7D'))).toBe(true))

  await userEvent.click(region)
  await userEvent.click(await screen.findByRole("option", { name: "(empty)" }))
  expect(onFiltersChange).toHaveBeenLastCalledWith({ region: "" })
  await waitFor(() => expect(calls.some(call => call.includes('dimensions=%7B%22region%22%3A%22%22%7D'))).toBe(true))

  const requestCountBeforeClear = calls.length
  await userEvent.click(region)
  await userEvent.click(await screen.findByRole("option", { name: "All values" }))
  expect(onFiltersChange).toHaveBeenLastCalledWith({})
  expect(region).toHaveTextContent("All values")
  await waitFor(() => expect(calls.slice(requestCountBeforeClear).some(call => call.startsWith("/api/stats?") && !call.includes("dimensions="))).toBe(true))
})

test("matrix selects keep axes distinct, ignore disabled choices and update the metric", async () => {
  const calls = stubFetch({ "/api/stats": (url: URL) => jsonResponse(filteredProfileStats(url)), "/api/profiles": profilesResponse() })
  renderApp("/stats")
  await screen.findByRole("button", { name: /component api, project alpha:/ })
  const rows = screen.getByRole("combobox", { name: "Rows" })
  const columns = screen.getByRole("combobox", { name: "Columns" })

  await userEvent.click(columns)
  const disabledRow = await screen.findByRole("option", { name: "component" })
  expect(disabledRow).toHaveAttribute("aria-disabled", "true")
  fireEvent.click(disabledRow)
  await userEvent.keyboard("{ArrowUp}{Enter}{Escape}")
  expect(columns).toHaveTextContent("project")

  await userEvent.click(columns)
  await userEvent.click(await screen.findByRole("option", { name: "region" }))
  await waitFor(() => expect(calls.some(call => call.includes("rowDimension=component") && call.includes("columnDimension=region"))).toBe(true))

  await userEvent.click(rows)
  await userEvent.click(await screen.findByRole("option", { name: "region" }))
  await waitFor(() => expect(calls.some(call => call.includes("rowDimension=region") && call.includes("columnDimension=component"))).toBe(true))

  await userEvent.click(rows)
  await userEvent.click(await screen.findByRole("option", { name: "project" }))
  await waitFor(() => expect(calls.some(call => call.includes("rowDimension=project") && call.includes("columnDimension=component"))).toBe(true))

  await userEvent.click(screen.getByRole("combobox", { name: "Metric" }))
  await userEvent.click(await screen.findByRole("option", { name: "Failed operations" }))
  expect(screen.getByText(/Visible total: 1 \(3 operations\)/)).toBeInTheDocument()
})

test("cell navigation keeps the exact stats window across a minute boundary", async () => {
  let now = new Date("2026-10-09T12:34:59.000Z").getTime()
  vi.spyOn(Date, "now").mockImplementation(() => now)
  try {
    const calls = stubFetch({
      "/api/stats": (url: URL) => jsonResponse(filteredProfileStats(url)),
      "/api/profiles": profilesResponse(),
      "/api/operations": { items: [], nextCursor: null },
    })
    renderApp("/stats")
    const cell = await screen.findByRole("button", { name: /component api, project alpha:/ })
    const statisticsRequest = calls.find(call => call.startsWith("/api/stats?") && call.includes("profile=app"))
    const statsWindow = new URL(`http://local${statisticsRequest}`).searchParams
    expect(statsWindow.get("to")).toBe("2026-10-09T12:34:00.000Z")

    now = new Date("2026-10-09T12:35:01.000Z").getTime()
    fireEvent.click(cell)
    expect(await screen.findByText("Filtered operation history")).toBeInTheDocument()
    const operationsRequest = calls.find(call => call.startsWith("/api/operations?"))
    const operationsWindow = new URL(`http://local${operationsRequest}`).searchParams
    expect(operationsWindow.get("from")).toBe(statsWindow.get("from"))
    expect(operationsWindow.get("to")).toBe(statsWindow.get("to"))
    expect(operationsWindow.get("profile")).toBe("app")
    expect(JSON.parse(operationsWindow.get("dimensions") ?? "{}")).toEqual({ component: "api", project: "alpha" })
  } finally {
    vi.restoreAllMocks()
  }
})

// The default userEvent keyboard is shared by the file. Per-keystroke typing
// keeps going after a 5s timeout and lands in the next test's input.
function setMatrixSearch(value: string) {
  fireEvent.change(screen.getByRole("textbox", { name: "Search row and column values" }), { target: { value } })
}

function jsonResponse(value: unknown) {
  return new Response(JSON.stringify(value), { status: 200, headers: { "Content-Type": "application/json" } })
}

function profilesResponse() {
  return {
    status: "valid", message: null, profiles: ["app", "solo", "empty"].map(name => ({
      name, engine: "sqlserver", server: "server-{region}", database: name === "app" ? "{project}.{component}" : "db",
      auth: "sql", sqlUser: null, passwordEnvVar: null, sslMode: null, trustServerCertificate: false,
      tls: "verify", rootCertificate: null,
      vars: name === "app" ? [{ name: "project", rule: ".*" }, { name: "component", rule: ".*" }, { name: "region", rule: ".*" }]
        : name === "solo" ? [{ name: "region", rule: ".*" }] : [],
    })),
  }
}

function profileStats(profile: string | null) {
  const response = stats({ profileOperations: [
    { profile: "app", operations: 3 }, { profile: "solo", operations: 2 }, { profile: "empty", operations: 1 },
  ] })
  if (profile === "solo") {
    response.profileDimensions = {
      profile: "solo", profileDefinitionAvailable: true, operations: 2,
      dimensions: [{ name: "region", values: [dimensionValue("region", "west", 2, 20)] }],
      targets: [{ profile: "solo", database: "db", engine: "sqlserver", server: "server-west", count: 2 }], targetCount: 1, matrix: null,
    }
  } else if (profile === "empty") {
    response.profileDimensions = { profile: "empty", profileDefinitionAvailable: true, operations: 1, dimensions: [],
      targets: [{ profile: "empty", database: "db", engine: "sqlserver", server: "server", count: 1 }], targetCount: 1, matrix: null }
  } else {
    const api = dimensionValue("component", "api", 2, 30, 0, 1)
    const web = dimensionValue("component", "web", 1, null, 1, 0)
    const alpha = dimensionValue("project", "alpha", 2, 30, 0, 1)
    const beta = dimensionValue("project", "beta", 1, null, 1, 0)
    response.profileDimensions = {
      profile: "app", profileDefinitionAvailable: true, operations: 3,
      dimensions: [
        { name: "component", values: [api, web] },
        { name: "project", values: [alpha, beta] },
        { name: "region", values: [dimensionValue("region", "west", 2, 20), dimensionValue("region", "east", 1, 10),
          dimensionValue("region", "", 1, 10), { ...dimensionValue("region", "", 0, null), isUnknown: true }] },
      ],
      targets: [{ profile: "app", database: "alpha.api", engine: "sqlserver", server: "server-eu", count: 3 }],
      targetCount: 1,
      matrix: {
        rowDimension: "component", columnDimension: "project",
        cells: [
          { row: api, column: alpha, metrics: { operations: 2, totalDurationMs: 30, durationAvailableOperations: 2, durationUnavailableOperations: 0, failed: 0, rejected: 1 } },
          { row: web, column: beta, metrics: { operations: 1, totalDurationMs: null, durationAvailableOperations: 0, durationUnavailableOperations: 1, failed: 1, rejected: 0 } },
        ],
        totals: { operations: 3, totalDurationMs: 30, durationAvailableOperations: 2, durationUnavailableOperations: 1, failed: 1, rejected: 1 },
      },
    }
  }
  return response
}

function filteredProfileStats(url: URL) {
  const response = profileStats(url.searchParams.get("profile"))
  const filterJson = url.searchParams.get("dimensions")
  if (!filterJson || url.searchParams.get("profile") !== "app") return response
  const filters = JSON.parse(filterJson) as Record<string, string | null>
  const matches = (value: DimensionValueSummary, name: string) => !(name in filters)
    || (filters[name] === null ? value.isUnknown : !value.isUnknown && value.value === filters[name])
  const matrix = response.profileDimensions.matrix
  if (matrix) {
    matrix.cells = matrix.cells.filter(cell => matches(cell.row, matrix.rowDimension) && matches(cell.column, matrix.columnDimension))
    response.profileDimensions.dimensions = response.profileDimensions.dimensions.map(dimension => ({
      ...dimension,
      values: dimension.values.filter(value => dimension.name === matrix.rowDimension
        ? matrix.cells.some(cell => cell.row.value === value.value && cell.row.isUnknown === value.isUnknown)
        : dimension.name === matrix.columnDimension
          ? matrix.cells.some(cell => cell.column.value === value.value && cell.column.isUnknown === value.isUnknown)
          : matches(value, dimension.name)),
    }))
    matrix.totals = {
      operations: matrix.cells.reduce((sum, cell) => sum + cell.metrics.operations, 0),
      totalDurationMs: matrix.cells.reduce<number | null>((sum, cell) => sum === null ? cell.metrics.totalDurationMs : sum + (cell.metrics.totalDurationMs ?? 0), null),
      durationAvailableOperations: matrix.cells.reduce((sum, cell) => sum + cell.metrics.durationAvailableOperations, 0),
      durationUnavailableOperations: matrix.cells.reduce((sum, cell) => sum + cell.metrics.durationUnavailableOperations, 0),
      failed: matrix.cells.reduce((sum, cell) => sum + cell.metrics.failed, 0),
      rejected: matrix.cells.reduce((sum, cell) => sum + cell.metrics.rejected, 0),
    }
  }
  response.profileDimensions.operations = matrix?.totals.operations ?? 0
  response.profileDimensions.targets = response.profileDimensions.targets.map(target => ({ ...target, count: matrix?.totals.operations ?? 0 }))
  return response
}

function dimensionValue(name: string, value: string, operations: number, totalDurationMs: number | null, failed = 0, rejected = 0): DimensionValueSummary {
  return { name, value, isUnknown: false, source: "recorded", operations, percentage: operations / 3 * 100,
    totalDurationMs, durationAvailableOperations: totalDurationMs === null ? 0 : operations,
    durationUnavailableOperations: totalDurationMs === null ? operations : 0, failed, rejected }
}

function matrixMetrics(operations: number, totalDurationMs: number) {
  return { operations, totalDurationMs, durationAvailableOperations: operations, durationUnavailableOperations: 0, failed: 0, rejected: 0 }
}

test("KPI counts lead the failure rate and legacy volumes are excluded from output", async () => {
  const response = stats({ operations: [{ key: "query", count: 4 }], statuses: [{ key: "failed", count: 1 }, { key: "rejected", count: 2 }], sessionCount: 2 })
  response.workflowCosts = [{ ...response.workflowCosts[0], accountingKind: "legacy-artifact-volume", outputBytes: 999999, estimatedOutputTokens: 999999 }]
  stubFetch({ "/api/stats": response, "/api/profiles": profilesResponse() })
  renderApp("/stats")
  expect(await screen.findByText("1 / 2")).toBeInTheDocument()
  expect(screen.getByText("75% of 4 operations")).toBeInTheDocument()
  expect(screen.getByText("2 sessions")).toBeInTheDocument()
  expect(screen.getByText("No retained workflow-output accounting")).toBeInTheDocument()
  expect(screen.queryByText(/999,999/)).not.toBeInTheDocument()
})

test("a recorded dimension absent in the new range cannot leave an invisible aggregate filter", async () => {
  const requests: URL[] = []
  stubFetch({ "/api/stats": (url: URL) => {
    requests.push(url)
    const from = url.searchParams.get("from")
    const to = url.searchParams.get("to")
    const recent = from !== null && to !== null && Date.parse(to) - Date.parse(from) <= 24 * 60 * 60 * 1000
    const response = profileStats("app")
    if (!recent) response.profileDimensions.dimensions.push({ name: "legacy", values: [dimensionValue("legacy", "older", 3, 30)] })
    const hiddenFilter = recent && JSON.parse(url.searchParams.get("dimensions") ?? "{}").legacy !== undefined
    const count = hiddenFilter ? 0 : recent ? 2 : 3
    response.operations = count ? [{ key: "query", count }] : []
    response.statuses = count ? [{ key: "succeeded", count }] : []
    response.topSqlByDuration = count ? [{ sqlHash: recent ? "newcohort" : "oldcohort", count, totalDurationMs: 20, maxDurationMs: 10 }] : []
    if (recent && response.profileDimensions.matrix) {
      response.profileDimensions.matrix.cells = hiddenFilter ? [] : response.profileDimensions.matrix.cells.slice(0, 1)
      response.profileDimensions.matrix.totals = matrixMetrics(count, count * 10)
      response.profileDimensions.operations = count
    }
    return jsonResponse(response)
  }, "/api/profiles": profilesResponse() })
  renderApp("/stats")
  await screen.findByRole("combobox", { name: "legacy" })
  await userEvent.click(screen.getByRole("tab", { name: "All time" }))
  await userEvent.click(await screen.findByRole("combobox", { name: "legacy" }))
  await userEvent.click(await screen.findByRole("option", { name: "older" }))
  await waitFor(() => expect(requests.some(url => url.searchParams.get("dimensions")?.includes("legacy"))).toBe(true))
  await userEvent.click(screen.getByRole("tab", { name: "24 hours" }))
  expect(await screen.findByText(/Full-scope total: 2 \(2 operations\)/)).toBeInTheDocument()
  expect(await screen.findByText("newcohort")).toBeInTheDocument()
  expect(screen.queryByRole("combobox", { name: "legacy" })).not.toBeInTheDocument()
  const summary = screen.getByLabelText("Usage summary")
  expect(within(summary).getByText("2")).toBeInTheDocument()
  const currentAggregate = requests.filter(url => url.searchParams.has("from") && !url.searchParams.has("rowDimension")).at(-1)!
  expect(JSON.parse(currentAggregate.searchParams.get("dimensions") ?? "{}")).not.toHaveProperty("legacy")
})

test("retained dimensions survive an options failure on range change and recover without stale aggregate requests", async () => {
  const requests: URL[] = []
  let failOptions = true
  stubFetch({ "/api/stats": (url: URL) => {
    requests.push(url)
    if (url.searchParams.has("from") && Date.parse(url.searchParams.get("to")!) - Date.parse(url.searchParams.get("from")!) <= 24 * 60 * 60 * 1000 && url.searchParams.get("profile") === "app" && failOptions) {
      return new Response("dimension lookup unavailable", { status: 500 })
    }
    return jsonResponse(filteredProfileStats(url))
  }, "/api/profiles": profilesResponse() })
  const { client } = renderApp("/stats")
  await screen.findByRole("combobox", { name: "project" })
  await userEvent.click(screen.getByRole("tab", { name: "All time" }))
  await userEvent.click(await screen.findByRole("combobox", { name: "project" }))
  await userEvent.click(await screen.findByRole("option", { name: "alpha" }))
  await waitFor(() => expect(requests.some(url => url.searchParams.get("dimensions")?.includes("alpha"))).toBe(true))
  requests.length = 0
  await userEvent.click(screen.getByRole("tab", { name: "24 hours" }))
  expect(await screen.findByText("Request failed")).toBeInTheDocument()
  expect(screen.queryByLabelText("Usage summary")).not.toBeInTheDocument()
  expect(requests.some(url => url.searchParams.has("dimensions"))).toBe(false)
  failOptions = false
  await client.invalidateQueries({ queryKey: ["stats"] })
  expect(await screen.findByRole("combobox", { name: "project" })).toHaveTextContent("alpha")
  await waitFor(() => expect(requests.some(url => url.searchParams.get("dimensions")?.includes("alpha"))).toBe(true))
  expect(await screen.findByLabelText("Usage summary")).toBeInTheDocument()
})
