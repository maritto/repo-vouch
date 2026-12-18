import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { ApiError } from '../core/api-error';
import { confirmedLookup, problem } from '../../testing/fixtures';
import { FakeApi, createFakeApi, provideFakeApi } from '../../testing/fake-api';
import { LOOKUP_STATE_KEY, SearchForm } from './search-form';

describe('SearchForm', () => {
  let api: FakeApi;

  async function setup() {
    api = createFakeApi();
    TestBed.configureTestingModule({ providers: [provideRouter([]), provideFakeApi(api)] });
    const fixture = TestBed.createComponent(SearchForm);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    const type = (id: string, value: string) => {
      const input = el.querySelector(id) as HTMLInputElement | HTMLSelectElement;
      input.value = value;
      input.dispatchEvent(new Event(input.tagName === 'SELECT' ? 'change' : 'input'));
    };
    const submit = async () => {
      el.querySelector('form')!.dispatchEvent(new Event('submit'));
      await fixture.whenStable();
    };
    return { fixture, el, type, submit };
  }

  it('sends the input as typed and navigates to the canonical /repo route with the ref', async () => {
    const { type, submit } = await setup();
    const router = TestBed.inject(Router);
    const nav = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    api.lookup.mockResolvedValue(confirmedLookup());

    type('#rv-repo', '  https://github.com/acme-labs/fast-json.git ');
    type('#rv-ref', 'main');
    type('#rv-reftype', 'branch');
    await submit();

    expect(api.lookup).toHaveBeenCalledWith({
      repository: 'https://github.com/acme-labs/fast-json.git',
      ref: 'main',
      refType: 'branch',
    });
    expect(nav).toHaveBeenCalledWith(['/repo', 'github.com', 'acme-labs', 'fast-json'], {
      queryParams: { ref: 'main', refType: 'branch' },
      state: { [LOOKUP_STATE_KEY]: expect.objectContaining({ repository: 'github.com/acme-labs/fast-json' }) },
    });
  });

  it('shows invalid_repository inline at the repository field', async () => {
    const { el, type, submit } = await setup();
    api.lookup.mockRejectedValue(
      ApiError.fromHttpError(
        new HttpErrorResponse({
          status: 400,
          error: problem('invalid_repository', 400, { detail: "Pass the branch, tag or commit in 'ref'." }),
        }),
      ),
    );
    type('#rv-repo', 'github.com/acme-labs/fast-json/tree/main');
    await submit();
    expect(el.querySelector('#rv-repo')?.getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('#rv-repo-err')?.textContent).toContain("Pass the branch, tag or commit in 'ref'.");
  });

  it('shows invalid_ref at the ref field', async () => {
    const { el, type, submit } = await setup();
    api.lookup.mockRejectedValue(
      ApiError.fromHttpError(new HttpErrorResponse({ status: 400, error: problem('invalid_ref', 400) })),
    );
    type('#rv-repo', 'acme/x');
    type('#rv-ref', 'bad..ref');
    await submit();
    expect(el.querySelector('#rv-ref-err')?.textContent).toContain('detail for invalid_ref');
  });

  it('requires a repository without calling the API', async () => {
    const { el, submit } = await setup();
    await submit();
    expect(api.lookup).not.toHaveBeenCalled();
    expect(el.querySelector('#rv-repo-err')?.textContent).toContain('Enter a repository');
  });
});
