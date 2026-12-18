import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { checkRequest } from '../../testing/fixtures';
import { createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { CheckRequest } from '../core/models';
import { RequestStatusView } from './request-status';

describe('RequestStatusView models line (api-web.md 8.4)', () => {
  async function render(initial: CheckRequest): Promise<HTMLElement> {
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideFakeApi(createFakeApi())] });
    const fixture = TestBed.createComponent(RequestStatusView);
    fixture.componentRef.setInput('requestId', initial.id);
    fixture.componentRef.setInput('initial', initial);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    return el;
  }

  it('lists the models of a queued request reviewed by several models', async () => {
    const el = await render(checkRequest({ models: ['claude-opus-5-5', 'gpt-5'] }));
    expect(el.querySelector('.request-status__models')?.textContent).toContain(
      'Reviewed independently by 2 models: claude-opus-5-5, gpt-5.',
    );
  });

  it('lists the models of a running request', async () => {
    const el = await render(checkRequest({ status: 'running', queuePosition: null, models: ['a', 'b', 'c'] }));
    expect(el.querySelector('.request-status__models')?.textContent).toContain('a, b, c');
  });

  it('does not list a single default model', async () => {
    const el = await render(checkRequest());
    expect(el.querySelector('.request-status__models')).toBeNull();
  });
});
