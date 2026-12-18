import { TestBed } from '@angular/core/testing';
import { Verdict } from '../core/models';
import { VerdictBadge } from './verdict-badge';

describe('VerdictBadge (api-web.md 8.4)', () => {
  async function render(verdict: Verdict, prefix?: string): Promise<HTMLElement> {
    const fixture = TestBed.createComponent(VerdictBadge);
    fixture.componentRef.setInput('verdict', verdict);
    if (prefix) fixture.componentRef.setInput('prefix', prefix);
    await fixture.whenStable();
    return fixture.nativeElement.querySelector('.verdict') as HTMLElement;
  }

  it.each([
    ['safe', 'Safe', '✓'],
    ['scary', 'Scary', '!'],
    ['unsafe', 'Unsafe', '✕'],
  ] as const)('renders %s with a text label and its own glyph (not colour alone)', async (v, label, icon) => {
    const el = await render(v);
    expect(el.classList).toContain(`verdict--${v}`);
    expect(el.textContent).toContain(`Verdict: ${label}`);
    expect(el.querySelector('.verdict__icon')?.textContent?.trim()).toBe(icon);
    expect(el.querySelector('.verdict__icon')?.getAttribute('aria-hidden')).toBe('true');
  });

  it('uses the given screen-reader prefix for reason levels', async () => {
    const el = await render('scary', 'Level');
    expect(el.textContent).toContain('Level: Scary');
  });
});
