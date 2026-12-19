import { Component, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { Router } from '@angular/router';
import { AuthService } from './auth.service';

const MaxUsernameLength = 20;

@Component({
  selector: 'app-login',
  standalone: true,
  imports: [FormsModule],
  template: `
    <div class="card auth stack">
    <h2>{{ registering ? 'Create account' : 'Welcome back' }}</h2>
    @if (sessionExpired) { <div class="info">Your session expired. Please sign in again.</div> }
    <input placeholder="Username" [(ngModel)]="username" name="username" maxlength="20">
    @if (registering) {
      <input placeholder="Email" [(ngModel)]="email" name="email">
    }
    <input type="password" placeholder="Password" [(ngModel)]="password" name="password"
           (keyup.enter)="submit()">
    <button class="primary" (click)="submit()">{{ registering ? 'Create account' : 'Login' }}</button>
    <button (click)="registering = !registering; error = ''">
      {{ registering ? 'Back to login' : 'Register' }}
    </button>
    @if (error) { <div class="error">{{ error }}</div> }
    </div>
  `
})
export class LoginComponent implements OnInit {
  username = '';
  email = '';
  password = '';
  registering = false;
  error = '';
  sessionExpired = false;

  constructor(private auth: AuthService, private http: HttpClient, private router: Router) {}

  ngOnInit() {
    // Set when a request was rejected with an expired token while a page was open.
    this.sessionExpired = this.auth.consumeExpiredFlag();
  }

  submit() {
    this.error = '';
    if (this.registering) {
      if (this.username.length > MaxUsernameLength) {
        this.error = `Username must be ${MaxUsernameLength} characters or fewer`; return;
      }
      this.http.post('/api/users', { username: this.username, email: this.email, password: this.password })
        .subscribe({
          next: () => this.doLogin(),
          error: e => this.error = this.describe(e, 'Registration failed')
        });
    } else {
      this.doLogin();
    }
  }

  private doLogin() {
    this.auth.login(this.username, this.password).subscribe({
      next: () => this.router.navigate(['/users']),
      error: () => this.error = 'Invalid username or password'
    });
  }

  private describe(e: any, fallback: string): string {
    if (Array.isArray(e?.error)) return e.error.map((x: any) => x.description).join(' ');
    if (e?.error?.errors) {
      const msgs = Object.values(e.error.errors).flat() as string[];
      if (msgs.length) return msgs.join(' ');
    }
    return fallback;
  }
}
