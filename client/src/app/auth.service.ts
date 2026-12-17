import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { tap } from 'rxjs';

@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly key = 'token';

  constructor(private http: HttpClient) {}

  get token(): string | null {
    return localStorage.getItem(this.key);
  }

  get loggedIn(): boolean {
    return !!this.token;
  }

  login(username: string, password: string) {
    return this.http
      .post<{ token: string }>('/api/users/login', { username, password })
      .pipe(tap(r => localStorage.setItem(this.key, r.token)));
  }

  logout(): void {
    localStorage.removeItem(this.key);
  }
}
