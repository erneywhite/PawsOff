import type { APIRoute } from 'astro';
import { strings } from '../i18n/strings';
import { GITHUB, KOFI, RELEASED } from '../lib/release';

// Выжимка о программе для ИИ-ассистентов (llmstxt.org), собирается из текстов страницы.
export const GET: APIRoute = ({ site }) => {
  const t = strings.en;
  const list = (rows: string[][]) => rows.map(([a, b]) => `- ${a}: ${b}`).join('\n');
  const md = `# Pawsoff

> ${t.description}

The program speaks about itself in the first person. ${RELEASED ? t.end.nowBody : `Not released yet. ${t.end.soonBody}`}

- Requirements: ${t.get.req}
- Guards: ${t.programs.names.join(', ')}

${list(t.programs.notes)}

## Limits

${list(t.limits.main)}
${t.limits.more.map((x) => `- ${x}`).join('\n')}

## Links

${site ? `- [Website](${new URL('/', site).href})\n` : ''}${RELEASED ? `- [Source code](${GITHUB})\n- [Downloads](${GITHUB}/releases/latest)\n` : ''}- [Support the author](${KOFI})

## Questions

${t.faq.items.map(([q, a]) => `### ${q}\n\n${a}`).join('\n\n')}
`;
  return new Response(md, { headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
};
