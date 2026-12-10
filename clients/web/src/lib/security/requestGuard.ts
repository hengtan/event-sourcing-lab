import { isSafeSegment, isUuid } from "./ids";

export interface GuardOptions {
  allowedOrigins: readonly string[];
  strictIds?: boolean;
  nonUuidIdPaths?: readonly string[];
}

interface GuardCall {
  request: Request;
  schemaPath: string;
  params: { path?: Record<string, unknown> };
}

const refusal = (code: string): Response =>
  new Response(JSON.stringify({ title: code, status: 400 }), { status: 400, headers: { "content-type": "application/problem+json" } });

const looksLikeId = (name: string): boolean => name === "id" || name.endsWith("Id");

export function requestGuard(options: GuardOptions) {
  const origins = new Set(options.allowedOrigins);
  const exempt = new Set(options.nonUuidIdPaths ?? []);
  return {
    onRequest({ request, schemaPath, params }: GuardCall): Response | undefined {
      let url: URL;
      try {
        url = new URL(request.url);
      } catch {
        return refusal("client.invalid_request");
      }
      if (!origins.has(url.origin) || url.username || url.password) return refusal("client.invalid_origin");
      const segments = url.pathname.split("/").slice(1);
      for (const segment of segments) {
        if (segment === "") continue;
        let decoded: string;
        try {
          decoded = decodeURIComponent(segment);
        } catch {
          return refusal("client.invalid_identifier");
        }
        if (!isSafeSegment(decoded) || decoded !== segment) return refusal("client.invalid_identifier");
      }
      if (options.strictIds && !exempt.has(schemaPath)) {
        for (const [name, value] of Object.entries(params.path ?? {})) {
          if (looksLikeId(name) && !isUuid(value)) return refusal("client.invalid_identifier");
        }
      }
      return undefined;
    },
  };
}
