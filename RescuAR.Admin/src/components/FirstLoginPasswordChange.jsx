import React, { useState } from 'react';
import { AlertCircle, CheckCircle2, KeyRound, LockKeyhole } from 'lucide-react';
import BrandLogo from './BrandLogo';
import { supabase } from '../supabaseClient';
import './FirstLoginPasswordChange.css';

const passwordHint = 'Use 12–128 characters with uppercase and lowercase letters, a number, and a symbol such as ! or @.';

// Read the form itself so password managers that fill inputs without firing
// a change event can still submit. Keep only feedback in component state.
function checkForm(form) {
  const { temporaryPassword, newPassword, confirmation } = form.elements;
  const password = newPassword.value;
  if (!temporaryPassword.value) {
    return { field: 'temporaryPassword', text: 'Enter the temporary password you used to sign in.' };
  }
  if (!password) {
    return { field: 'newPassword', text: 'Enter a new password. ' + passwordHint };
  }
  if (password.length < 12 || password.length > 128) {
    return { field: 'newPassword', text: `Use 12–128 characters. You entered ${password.length}.` };
  }

  // Match the rules in rbac-admin-provision. Supabase verifies the temporary password.
  const missing = [];
  if (!/[A-Z]/.test(password)) missing.push('an uppercase letter');
  if (!/[a-z]/.test(password)) missing.push('a lowercase letter');
  if (!/\d/.test(password)) missing.push('a number');
  if (!/[^a-zA-Z0-9]/.test(password)) missing.push('a symbol such as ! or @');
  if (missing.length) {
    const items = new Intl.ListFormat('en').format(missing);
    return { field: 'newPassword', text: `Your new password needs ${items}.` };
  }
  if (password === temporaryPassword.value) {
    return { field: 'newPassword', text: 'Choose a new password different from the temporary password.' };
  }
  if (!confirmation.value) {
    return { field: 'confirmation', text: 'Re-enter your new password to confirm it.' };
  }
  if (password !== confirmation.value) {
    return { field: 'confirmation', text: 'The new passwords do not match. Check both entries, including capital letters and spaces.' };
  }
  return null;
}

export default function FirstLoginPasswordChange({ email, onComplete, onSignOut, signOutError }) {
  const [busy, setBusy] = useState(false);
  const [feedback, setFeedback] = useState({ text: passwordHint });
  const [message, setMessage] = useState('');

  const handleInput = (event) => {
    const form = event.currentTarget;
    const issue = checkForm(form);
    setMessage('');
    if (!issue) {
      setFeedback({ text: 'The new passwords match and meet the requirements.', ready: true });
    } else if (form.elements.namedItem(issue.field).value) {
      setFeedback(issue);
    } else {
      // Prompt for the next empty field without marking it invalid while typing.
      setFeedback({ text: issue.text });
    }
  };

  const submit = async (event) => {
    event.preventDefault();
    if (busy) return;
    const form = event.currentTarget;
    const problem = checkForm(form);
    setMessage('');
    if (problem) {
      setFeedback(problem);
      form.elements.namedItem(problem.field).focus();
      return;
    }

    const temporaryPassword = form.elements.temporaryPassword.value;
    const password = form.elements.newPassword.value;
    setFeedback({ text: passwordHint });
    setBusy(true);
    try {
      const { data, error } = await supabase.functions.invoke('rbac-admin-provision', {
        body: { action: 'complete_first_login', temporaryPassword, newPassword: password },
      });
      if (error) {
        let reason = error.message || 'Unable to update your password.';
        try { const details = await error.context?.json?.(); if (details?.error) reason = details.error; } catch { /* Keep the original message. */ }
        throw new Error(reason);
      }
      if (data?.updated !== true) throw new Error('Password update was not confirmed.');
      form.reset();
      onComplete?.();
    } catch (error) {
      setMessage(error.message || 'Password update failed.');
    } finally {
      setBusy(false);
    }
  };

  return <main className="rbac-first-login-shell">
    <section className="rbac-first-login-card" aria-label="First login password change">
      <div className="rbac-first-login-brand"><BrandLogo variant="auth" /></div>
      <div className="rbac-first-login-icon"><LockKeyhole size={24} /></div>
      <h1>Set your administrator password</h1>
      <p>You're signed in as <strong>{email}</strong>. Replace the temporary password before accessing RescuAR Admin.</p>
      <form onSubmit={submit} onInput={handleInput} noValidate method="post" className="rbac-first-login-form">
        <label htmlFor="first-admin-temp-password">Temporary password</label>
        <input id="first-admin-temp-password" name="temporaryPassword" type="password" autoComplete="current-password"
          required maxLength={128} readOnly={busy} aria-invalid={feedback.field === 'temporaryPassword'} aria-describedby="first-login-feedback" />
        <label htmlFor="first-admin-new-password">New password</label>
        <input id="first-admin-new-password" name="newPassword" type="password" autoComplete="new-password"
          required minLength={12} maxLength={128} readOnly={busy} aria-invalid={feedback.field === 'newPassword'} aria-describedby="first-login-feedback" />
        <label htmlFor="first-admin-confirm-password">Confirm new password</label>
        <input id="first-admin-confirm-password" name="confirmation" type="password" autoComplete="new-password"
          required minLength={12} maxLength={128} readOnly={busy} aria-invalid={feedback.field === 'confirmation'} aria-describedby="first-login-feedback" />
        <p id="first-login-feedback" className={feedback.field ? 'rbac-first-login-error' : 'rbac-first-login-hint'} role="status" aria-atomic="true">
          {feedback.field ? <AlertCircle size={16} aria-hidden="true" /> :
            feedback.ready ? <CheckCircle2 size={16} aria-hidden="true" /> : <KeyRound size={15} aria-hidden="true" />}
          {feedback.text}
        </p>
        {message && <p className="rbac-first-login-error" role="alert"><AlertCircle size={16}/>{message}</p>}
        <button className="rbac-first-login-submit" type="submit" disabled={busy}>{busy ? 'Updating password…' : <><CheckCircle2 size={17}/> Save Password & Continue</>}</button>
      </form>
      <button className="rbac-first-login-signout" type="button" onClick={onSignOut} disabled={busy}>Sign out instead</button>
      {signOutError && <p className="rbac-first-login-error" role="alert">{signOutError}</p>}
    </section>
  </main>;
}
