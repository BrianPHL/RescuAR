import React, { useState } from 'react';
import { AlertCircle, CheckCircle2, Eye, EyeOff, KeyRound, LockKeyhole } from 'lucide-react';
import BrandLogo from './BrandLogo';
import { supabase } from '../supabaseClient';
import './FirstLoginPasswordChange.css';

// Keep this minimum aligned with Supabase Auth and rbac-admin-provision.
const minPasswordLength = 13;
const passwordHint = `Use ${minPasswordLength}–128 characters with uppercase and lowercase letters, a number, and a symbol such as ! or @.`;

function PasswordField({ id, name, label, visible, onToggle, busy, invalid }) {
  const temporary = name === 'temporaryPassword';
  const description = name === 'confirmation' ? 'password confirmation' : label.toLowerCase();
  const action = `${visible ? 'Hide' : 'Show'} ${description}`;
  return <>
    <label htmlFor={id}>{label}</label>
    <div className="auth-input-shell">
      <input id={id} name={name} type={visible ? 'text' : 'password'}
        autoComplete={temporary ? 'current-password' : 'new-password'}
        spellCheck={false} autoCapitalize="none" autoCorrect="off"
        required minLength={temporary ? undefined : minPasswordLength} maxLength={128}
        readOnly={busy} aria-invalid={invalid} aria-describedby="first-login-feedback"
        style={{ paddingRight: 48, minWidth: 0 }} />
      <button type="button" className="auth-password-toggle"
        style={{ right: 2, width: 42, height: 42, borderRadius: 6 }}
        aria-label={action} title={action} aria-controls={id}
        disabled={busy} onClick={() => onToggle(name)}>
        {visible ? <EyeOff size={18} aria-hidden="true" /> : <Eye size={18} aria-hidden="true" />}
      </button>
    </div>
  </>;
}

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
  if (password.length < minPasswordLength || password.length > 128) {
    return { field: 'newPassword', text: `Use ${minPasswordLength}–128 characters. You entered ${password.length}.` };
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
  const [visible, setVisible] = useState({});

  const toggleVisibility = (name) => {
    setVisible((previous) => ({ ...previous, [name]: !previous[name] }));
  };

  const handleSignOut = () => {
    setVisible({});
    onSignOut?.();
  };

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
    setVisible({});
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
        <PasswordField id="first-admin-temp-password" name="temporaryPassword" label="Temporary password"
          visible={visible.temporaryPassword} onToggle={toggleVisibility} busy={busy} invalid={feedback.field === 'temporaryPassword'} />
        <PasswordField id="first-admin-new-password" name="newPassword" label="New password"
          visible={visible.newPassword} onToggle={toggleVisibility} busy={busy} invalid={feedback.field === 'newPassword'} />
        <PasswordField id="first-admin-confirm-password" name="confirmation" label="Confirm new password"
          visible={visible.confirmation} onToggle={toggleVisibility} busy={busy} invalid={feedback.field === 'confirmation'} />
        <p id="first-login-feedback" className={feedback.field ? 'rbac-first-login-error' : 'rbac-first-login-hint'} role="status" aria-atomic="true">
          {feedback.field ? <AlertCircle size={16} aria-hidden="true" /> :
            feedback.ready ? <CheckCircle2 size={16} aria-hidden="true" /> : <KeyRound size={15} aria-hidden="true" />}
          {feedback.text}
        </p>
        {message && <p className="rbac-first-login-error" role="alert"><AlertCircle size={16}/>{message}</p>}
        <button className="rbac-first-login-submit" type="submit" disabled={busy}>{busy ? 'Updating password…' : <><CheckCircle2 size={17}/> Save Password & Continue</>}</button>
      </form>
      <button className="rbac-first-login-signout" type="button" onClick={handleSignOut} disabled={busy}>Sign out instead</button>
      {signOutError && <p className="rbac-first-login-error" role="alert">{signOutError}</p>}
    </section>
  </main>;
}
