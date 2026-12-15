import { context, propagation } from "@opentelemetry/api";

// Apply the active Next span to trusted web → api requests. When telemetry is disabled,
// the OpenTelemetry API is a no-op and leaves the original request headers untouched.
export function injectInternalTraceHeaders(headers: Headers): void {
  propagation.inject(context.active(), headers, {
    set: (carrier, name, value) => carrier.set(name, value),
  });
}
