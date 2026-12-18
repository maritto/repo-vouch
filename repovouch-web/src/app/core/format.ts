import { InputRefType, Location, Ref, ReportSummary, ServerInfo, Verdict } from './models';

export interface VerdictMeta {
  label: string;
  /** Glyph shown next to the label so the verdict never relies on colour alone. */
  icon: string;
  summary: string;
}

/** api-web.md 8.4: green "Safe", amber "Scary", red "Unsafe". */
export const VERDICT_META: Record<Verdict, VerdictMeta> = {
  safe: {
    label: 'Safe',
    icon: '✓',
    summary: 'An AI reviewer read this commit and found nothing concerning. This is not a guarantee.',
  },
  scary: {
    label: 'Scary',
    icon: '!',
    summary: 'Looks legitimate, but does something you should know about before using it.',
  },
  unsafe: {
    label: 'Unsafe',
    icon: '✕',
    summary: 'Evidence of intentionally malicious behaviour.',
  },
};

/** SM 5.2. Unknown categories (open enum) render as "Other" (api-web.md 8.4). */
const CATEGORY_LABEL: Record<string, string> = {
  data_exfiltration: 'Data exfiltration',
  remote_access: 'Remote access',
  remote_code_execution: 'Remote code execution',
  obfuscation: 'Obfuscation',
  destructive: 'Destructive',
  cryptomining: 'Crypto-mining',
  prompt_injection: 'Prompt injection',
  other: 'Other',
};

export function categoryLabel(category: string): string {
  return CATEGORY_LABEL[category] ?? 'Other';
}

/** SM 6.2, labels from api-web.md 8.4. Unknown reasons render generically. */
const SKIP_REASON_LABEL: Record<string, string> = {
  binary: 'binary',
  vendored: 'third-party code',
  generated: 'generated',
  too_large: 'too large',
  budget: 'over the review budget',
};

export function skipReasonLabel(reason: string): string {
  return SKIP_REASON_LABEL[reason] ?? reason.replace(/[_.-]+/g, ' ');
}

/** `{path}:{startLine}-{endLine}`, or just `{path}` for a whole file (api-web.md 8.4). */
export function locationText(loc: Location): string {
  if (loc.startLine == null) return loc.path;
  return `${loc.path}:${loc.startLine}-${loc.endLine ?? loc.startLine}`;
}

export function shortSha(sha: string | null | undefined, length = 12): string {
  return sha ? sha.slice(0, length) : '';
}

/** Human description of a `Ref` (SM 3.4). */
export function describeRef(ref: Ref | null | undefined): string {
  if (!ref) return '';
  switch (ref.type) {
    case 'default_branch':
      return ref.name ? `default branch (${ref.name})` : 'default branch';
    case 'branch':
      return `branch ${ref.name ?? ''}`.trim();
    case 'tag':
      return `tag ${ref.name ?? ''}`.trim();
    case 'commit':
      return `commit ${shortSha(ref.name)}`;
    default:
      return ref.name ?? String(ref.type);
  }
}

/**
 * Returns the URL if its scheme is https or http (api-web.md 8.3), else null.
 * Used for `locations[].url`, `repository.url` and the operator's contact.
 */
export function safeHttpUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  try {
    const parsed = new URL(url);
    return parsed.protocol === 'https:' || parsed.protocol === 'http:' ? parsed.href : null;
  } catch {
    return null;
  }
}

/** `operatorContact` is a `mailto:` or `https:` URL (mcp-api.md 6.1). */
export function safeContactUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  try {
    const parsed = new URL(url);
    if (parsed.protocol === 'mailto:') return url;
    return safeHttpUrl(url);
  } catch {
    return null;
  }
}

/** Display text for a contact URL: strips `mailto:`. */
export function contactLabel(url: string): string {
  return url.startsWith('mailto:') ? url.slice('mailto:'.length).split('?')[0] : url;
}

export function formatDuration(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 0) return '';
  const units: [number, string][] = [
    [86400, 'day'],
    [3600, 'hour'],
    [60, 'minute'],
    [1, 'second'],
  ];
  for (const [size, name] of units) {
    if (seconds >= size) {
      const exact = seconds % size === 0;
      const n = Math.round(seconds / size);
      return `${exact ? '' : 'about '}${n} ${name}${n === 1 ? '' : 's'}`;
    }
  }
  return '0 seconds';
}

/** Relative time ("3 hours ago", "in 5 minutes"). */
export function relativeTime(iso: string, now: number = Date.now()): string {
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return '';
  const diff = Math.round((t - now) / 1000);
  const abs = Math.abs(diff);
  const rtf = new Intl.RelativeTimeFormat(undefined, { numeric: 'auto' });
  if (abs < 45) return rtf.format(diff, 'second');
  if (abs < 45 * 60) return rtf.format(Math.round(diff / 60), 'minute');
  if (abs < 22 * 3600) return rtf.format(Math.round(diff / 3600), 'hour');
  if (abs < 26 * 86400) return rtf.format(Math.round(diff / 86400), 'day');
  if (abs < 320 * 86400) return rtf.format(Math.round(diff / (30 * 86400)), 'month');
  return rtf.format(Math.round(diff / (365 * 86400)), 'year');
}

/** Absolute local time plus UTC, for titles and printing. */
export function absoluteTime(iso: string): string {
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return iso;
  return new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' }).format(t);
}

/**
 * Whether a report should be flagged as outdated (api-web.md 8.4): superseded by a newer report
 * of the same commit, or produced by another engine version than the server's. The model alone
 * does not make a report outdated: the API decides currency by `engineVersion` only, so a
 * different model is shown in the provenance line but offers no re-check.
 */
export function isOutdated(report: ReportSummary, info: ServerInfo | null): boolean {
  if (!report.isLatest) return true;
  return !!info && report.engineVersion !== info.engineVersion;
}

/** Query params for `/repo/{slug}` that look up exactly one commit. */
export function commitLookupParams(sha: string): { ref: string; refType: InputRefType } {
  return { ref: sha, refType: 'commit' };
}

/** Query params for `/repo/{slug}` that look up the given normalized ref again. */
export function refQueryParams(ref: Ref): { ref?: string; refType?: InputRefType } {
  if (ref.type === 'default_branch' || !ref.name) return {};
  return { ref: ref.name, refType: ref.type };
}

/** Router commands for `/repo/{slug}` (slug as path segments, api-web.md 7). */
export function repoRouteCommands(slug: string): string[] {
  return ['/repo', ...slug.split('/').filter((s) => s.length > 0)];
}
