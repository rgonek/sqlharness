import { vi } from "vitest"

// Page suites still use the real router and route components. The app shell
// has separate coverage for navigation, connection state and notifications.
vi.mock("@/components/AppLayout", async () => {
  const { Outlet } = await import("@tanstack/react-router")
  const { TooltipProvider } = await import("@/components/ui/tooltip")

  return {
    AppLayout: () => (
      <TooltipProvider>
        <main><Outlet /></main>
      </TooltipProvider>
    ),
  }
})
