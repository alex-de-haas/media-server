import { afterEach, describe, expect, it, vi } from "vitest";

import { register } from "./instrumentation";

const { setupNodeTelemetry } = vi.hoisted(() => ({ setupNodeTelemetry: vi.fn() }));
vi.mock("./otel-node", () => ({ setupNodeTelemetry }));

afterEach(() => {
  vi.unstubAllEnvs();
  vi.clearAllMocks();
});

describe("Next instrumentation", () => {
  it("does not install telemetry on Edge or without a collector endpoint", async () => {
    vi.stubEnv("NEXT_RUNTIME", "edge");
    vi.stubEnv("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:4318");
    await register();
    vi.stubEnv("NEXT_RUNTIME", "nodejs");
    vi.stubEnv("OTEL_EXPORTER_OTLP_ENDPOINT", undefined);
    await register();
    expect(setupNodeTelemetry).not.toHaveBeenCalled();
  });

  it("registers the Node SDK when the collector endpoint is configured", async () => {
    vi.stubEnv("NEXT_RUNTIME", "nodejs");
    vi.stubEnv("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:4318");
    await register();
    expect(setupNodeTelemetry).toHaveBeenCalledOnce();
  });
});
