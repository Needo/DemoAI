import { Component } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { AuthService } from './auth.service';

@Component({
  selector: 'app-root',
  standalone: true,
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  template: `
    <nav>
      <strong class="brand">Demo AI</strong>
      @if (auth.loggedIn) {
        <a routerLink="/users" routerLinkActive="active">Users</a>
        <a routerLink="/chat" routerLinkActive="active">Chat</a>
        <a routerLink="/logs" routerLinkActive="active">Logs</a>
        <a routerLink="/audit" routerLinkActive="active">Audit</a>
        <a routerLink="/settings" routerLinkActive="active">Settings</a>
        <span class="spacer"></span>
        <button class="sm" (click)="logout()">Logout</button>
      } @else {
        <span class="spacer"></span>
        <a routerLink="/login" routerLinkActive="active">Login</a>
      }
    </nav>
    <main><router-outlet /></main>
  `
})
export class AppComponent {
  constructor(public auth: AuthService, private router: Router) {}

  logout() {
    this.auth.logout();
    this.router.navigate(['/login']);
  }
}
