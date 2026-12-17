import { Component } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { Router } from '@angular/router';
import { AuthService } from './auth.service';

@Component({
  selector: 'app-login',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>{{ registering ? 'Register' : 'Login' }}</h2>
    <div><input placeholder="Username" [(ngModel)]="username" name="username"></div>
    @if (registering) {
      <div><input placeholder="Email" [(ngModel)]="email" name="email"></div>
    }
    <div><input type="password" placeholder="Password" [(ngModel)]="password" name="password"
                (keyup.enter)="submit()"></div>
    <button (click)="submit()">{{ registering ? 'Create account' : 'Login' }}</button>
    <button (click)="registering = !registering; error = ''">
      {{ registering ? 'Back to login' : 'Register' }}
    </button>
    @if (error) { <p class="error">{{ error }}</p> }
  `
})
export class LoginComponent {
  username = '';
  email = '';
  password = '';
  registering = false;
  error = '';

  constructor(private auth: AuthService, private http: HttpClient, private router: Router) {}

  submit() {
    this.error = '';
    if (this.registering) {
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
    return Array.isArray(e?.error) ? e.error.map((x: any) => x.description).join(' ') : fallback;
  }
}
