import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { tap } from 'rxjs';

@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly key = 'token';
  private readonly expiredKey = 'sessionExpired';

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
      .pipe(tap(r => {
        localStorage.setItem(this.key, r.token);
        // A fresh token means the previous session is no longer the reason to warn.
        localStorage.removeItem(this.expiredKey);
      }));
  }

  logout(): void {
    // Tell the server before discarding the token, so the session end lands in the audit
    // trail. Fire-and-forget: signing out must not stall or fail if that call errors, and
    // the local token is removed either way. An expired-token redirect deliberately skips
    // this - see markExpired().
    const token = this.token;
    if (token) {
      try { this.http.post('/api/users/logout', {}).subscribe({ error: () => {} }); }
      catch { /* a broken logout ping must not block signing out */ }
    }
    localStorage.removeItem(this.key);
  }

  /**
   * Records that a request was rejected because the token expired rather than because
   * the user signed out. The flag survives the redirect so the login page can explain
   * what happened - a silent bounce to /login is otherwise indistinguishable from a
   * wrong password. It is not a security boundary, only a message.
   */
  markExpired(): void {
    localStorage.setItem(this.expiredKey, '1');
    // Drop the token directly rather than calling logout(): the server would reject an
    // audit ping carrying an expired token, and an expiry is not a user-initiated sign-out,
    // so it should not appear in the trail as one.
    localStorage.removeItem(this.key);
  }

  consumeExpiredFlag(): boolean {
    const wasExpired = localStorage.getItem(this.expiredKey) === '1';
    if (wasExpired) localStorage.removeItem(this.expiredKey);
    return wasExpired;
  }
}
