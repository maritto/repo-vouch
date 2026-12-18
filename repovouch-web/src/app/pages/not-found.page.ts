import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';

@Component({
  selector: 'rv-not-found-page',
  imports: [RouterLink],
  template: `
    <header class="page-head">
      <h1>Page not found</h1>
      <p>This page does not exist. <a routerLink="/">Go to the start page</a> to look up a repository.</p>
    </header>
  `,
})
export class NotFoundPage {}
