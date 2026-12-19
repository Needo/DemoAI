import { inject } from '@angular/core';
import { HttpInterceptorFn } from '@angular/common/http';
import { CanActivateFn, Router } from '@angular/router';
import { catchError, throwError } from 'rxjs';
import { AuthService } from './auth.service';

export const authInterceptor: HttpInterceptorFn = (req, next) => {
  const auth = inject(AuthService);
  const router = inject(Router);
  const token = auth.token;

  // Every request carries a correlation id so all log lines it produces server-side
  // share one id. Paste that id into the Logs page filter to see the whole story.
  const headers: Record<string, string> = { 'X-Correlation-Id': newCorrelationId() };
  if (token) headers['Authorization'] = `Bearer ${token}`;
  const enriched = req.clone({ setHeaders: headers });

  return next(enriched).pipe(
    catchError(err => {
      // A 401 on any authenticated call means the token is no longer accepted - typically
      // it expired while a page sat open. Clear it and send the user to sign in, leaving
      // a flag so the login page can say why rather than appearing out of nowhere.
      if (err.status === 401 && token) {
        auth.markExpired();
        router.navigate(['/login']);
      }
      return throwError(() => err);
    })
  );
};

function newCorrelationId(): string {
  return crypto.randomUUID ? crypto.randomUUID().replace(/-/g, '').slice(0, 12)
                          : Math.random().toString(36).slice(2, 14);
}

export const authGuard: CanActivateFn = () => {
  const auth = inject(AuthService);
  const router = inject(Router);
  return auth.loggedIn ? true : router.createUrlTree(['/login']);
};
