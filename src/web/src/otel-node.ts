import { envDetector } from "@opentelemetry/resources";
import { NodeSDK } from "@opentelemetry/sdk-node";

import { bridgeConsoleToOtlp, createConsoleLogProcessor } from "./otel-logs";

let sdk: NodeSDK | undefined;

export function setupNodeTelemetry(): void {
  if (sdk || process.env.OTEL_SDK_DISABLED?.trim().toLowerCase() === "true") return;

  // Next provides request/fetch spans. Use one SDK for traces and logs so resources,
  // context propagation and app attribution agree, including Hosty's injected resource attributes.
  const instance = new NodeSDK({
    serviceName: process.env.OTEL_SERVICE_NAME || "media-server-web",
    resourceDetectors: [envDetector],
    // The old setup did not register a metric reader.
    metricReaders: [],
    logRecordProcessors: [createConsoleLogProcessor()],
  });

  instance.start();
  sdk = instance;
  bridgeConsoleToOtlp();

  const shutdown = (): void => {
    void instance.shutdown().catch(() => undefined);
  };
  process.once("SIGTERM", shutdown);
  process.once("SIGINT", shutdown);
}
