import { NextRequest, NextResponse } from "next/server";
import { hostyServerEnv } from "@/lib/hosty";
import { injectInternalTraceHeaders } from "@/lib/internal-trace-headers";
import { readIdentityToken } from "@/lib/host-auth";
import { ManagementRequestDiagnostics, managementRequestIdHeader } from "@/lib/management-request-diagnostics";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

// Headers that must not be copied across a proxy hop.
const HOP_BY_HOP = new Set([
  "connection",
  "keep-alive",
  "transfer-encoding",
  "upgrade",
  "host",
  "content-length",
]);

type RouteContext = { params: Promise<{ path: string[] }> };

/**
 * Backend-for-frontend proxy: forwards a same-origin request to the internal `api` service
 * (reached via HOSTY_SERVICE_API_URL) and attaches the validated Host identity as a bearer
 * token, which `api` re-validates against Core. Keeps the browser same-origin and iframe-safe.
 */
async function proxy(request: NextRequest, path: string[]): Promise<Response> {
  const diagnostics = ManagementRequestDiagnostics.start(request, path);
  try {
    return await forward(request, path, diagnostics);
  } catch (error) {
    diagnostics?.finish("failed", undefined, error);
    throw error;
  }
}

async function forward(request: NextRequest, path: string[], diagnostics: ManagementRequestDiagnostics | null): Promise<Response> {
  const token = readIdentityToken(request);
  if (!token) {
    diagnostics?.finish("unauthenticated", 401);
    return NextResponse.json({ error: "unauthenticated" }, { status: 401,
      headers: diagnostics ? { [managementRequestIdHeader]: diagnostics.requestId } : undefined });
  }

  const env = hostyServerEnv();
  const target = `${env.apiUrl}/${path.map(encodeURIComponent).join("/")}${request.nextUrl.search}`;

  const headers = new Headers();
  request.headers.forEach((value, key) => {
    if (!HOP_BY_HOP.has(key.toLowerCase())) {
      headers.set(key, value);
    }
  });
  headers.set("authorization", `Bearer ${token}`);
  if (diagnostics) headers.set(managementRequestIdHeader, diagnostics.requestId);

  injectInternalTraceHeaders(headers);
  const hasBody = request.method !== "GET" && request.method !== "HEAD";
  const init: RequestInit & { duplex?: "half" } = {
    method: request.method,
    headers,
    body: hasBody ? request.body : undefined,
    redirect: "manual",
    cache: "no-store",
  };
  if (hasBody) {
    init.duplex = "half";
  }

  let upstream: Response;
  try {
    diagnostics?.upstreamStarted();
    upstream = await fetch(target, init);
  } catch (error) {
    diagnostics?.finish("upstream_failed", 502, error);
    return NextResponse.json({ error: "upstream_unreachable" }, { status: 502,
      headers: diagnostics ? { [managementRequestIdHeader]: diagnostics.requestId } : undefined });
  }

  const responseHeaders = new Headers();
  upstream.headers.forEach((value, key) => {
    if (!HOP_BY_HOP.has(key.toLowerCase())) {
      responseHeaders.set(key, value);
    }
  });
  if (diagnostics) responseHeaders.set(managementRequestIdHeader, diagnostics.requestId);

  return new NextResponse(diagnostics ? diagnostics.responseBody(upstream) : upstream.body, { status: upstream.status, headers: responseHeaders });
}

export async function GET(request: NextRequest, context: RouteContext) {
  const { path } = await context.params;
  return proxy(request, path);
}

export async function POST(request: NextRequest, context: RouteContext) {
  const { path } = await context.params;
  return proxy(request, path);
}

export async function PUT(request: NextRequest, context: RouteContext) {
  const { path } = await context.params;
  return proxy(request, path);
}

export async function PATCH(request: NextRequest, context: RouteContext) {
  const { path } = await context.params;
  return proxy(request, path);
}

export async function DELETE(request: NextRequest, context: RouteContext) {
  const { path } = await context.params;
  return proxy(request, path);
}
