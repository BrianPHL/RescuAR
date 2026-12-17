# RescuAR Admin first-login password fix

Supabase Auth returned HTTP 422 because the password had 12 characters and this project requires at least 13. The previous form and server accepted 12. The server replaced the actual error with a generic message.

## To finish setup now

Choose a fresh, unique password with 13–128 characters, uppercase and lowercase letters, a digit and a symbol. Enter it identically in both new-password fields. You can satisfy the existing Supabase rule before deploying this patch.

Treat any password visible in a screenshot as exposed. Have the Superadmin invalidate any exposed temporary credential and arrange fresh onboarding. The app checks a saved fingerprint of the temporary password, so a reset in Auth alone does not refresh the first-login check.

## To apply the fix

1. Back up the two matching source files. Copy the included folders into the RescuAR.Admin project root. Keep any newer local changes. The React form retains the three eye buttons and live feedback. The server enforces the same minimum and checks that Supabase returned the expected user before completing activation.
2. Run the local checks with Node.js 22.13 or newer. They use simulated Auth responses.

   ```powershell
   node --test tests/firstLoginDiagnostics.test.mjs
   ```

3. Redeploy the web app through your normal Railway workflow. For local testing, run `npm run dev`.
4. Deploy the updated `supabase/functions/rbac-admin-provision/index.ts` to the existing Supabase function. Keep its current secrets and JWT verification settings. If your CLI is linked to the correct project, use the command below.

   ```powershell
   supabase functions deploy rbac-admin-provision
   ```

5. With a fresh test account, confirm a 12-character entry stops at the form with a 13-character minimum message. A matching 13-character pair that meets the other rules should reach Supabase. Confirm activation before considering setup complete.

No SQL migration or Supabase password policy change is needed. If you later change the minimum in Supabase, update `minPasswordLength` in both source files and the boundary test.

## If a different error appears

The updated function distinguishes password policy, access, rate limit and server errors. Search the function logs for the displayed reference or `first_login_update_failed`. The new event contains only a random reference, an HTTP status when available and recognized error codes or policy reasons. Check **Logs → Auth** for the original update. Keep passwords, tokens, identifiers and complete request bodies private.

[Auth errors](https://supabase.com/docs/guides/auth/debugging/error-codes) · [Project logs](https://supabase.com/docs/guides/observability/logs) · [Function deployment](https://supabase.com/docs/guides/functions/deploy)
