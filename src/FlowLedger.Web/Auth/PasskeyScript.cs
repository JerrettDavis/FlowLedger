namespace FlowLedger.Web.Auth;

/// <summary>
/// The only script on the account pages: a small same-origin file (the CSP forbids inline script) that runs the browser half of a WebAuthn ceremony.
/// It uses the platform's own JSON helpers (<c>parseCreationOptionsFromJSON</c>, <c>parseRequestOptionsFromJSON</c>, <c>toJSON</c>), so it never touches raw
/// credential bytes. It only reads data-* attributes the server rendered and posts back to the same origin with the antiforgery token.
/// </summary>
internal static class PasskeyScript
{
    public const string Path = "/auth/passkey.js";

    public const string Source = """
        (function () {
          'use strict';
          var supported = !!(window.PublicKeyCredential && PublicKeyCredential.parseCreationOptionsFromJSON && PublicKeyCredential.parseRequestOptionsFromJSON);

          function show(box, text) { if (box) { box.textContent = text; box.hidden = false; } }

          function postJson(url, token, body) {
            return fetch(url, {
              method: 'POST', credentials: 'same-origin',
              headers: { 'Content-Type': 'application/json', 'RequestVerificationToken': token },
              body: JSON.stringify(body)
            });
          }

          function postForm(url, fieldName, token, extra) {
            var f = new URLSearchParams();
            f.set(fieldName, token);
            Object.keys(extra || {}).forEach(function (k) { f.set(k, extra[k]); });
            return fetch(url, { method: 'POST', credentials: 'same-origin', body: f });
          }

          var login = document.querySelector('[data-passkey-login]');
          if (login) {
            var msg = document.getElementById('passkey-msg');
            if (!supported) { login.hidden = true; }
            login.addEventListener('click', async function () {
              try {
                var token = login.dataset.token;
                var opts = await postForm('/auth/passkey/login/options', login.dataset.field, token);
                if (!opts.ok) { throw new Error('options'); }
                var cred = await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(await opts.json()) });
                var done = await postJson('/auth/passkey/login?returnUrl=' + encodeURIComponent(login.dataset.return || '/'), token, cred.toJSON());
                if (!done.ok) { throw new Error('login'); }
                window.location.assign((await done.json()).redirect || '/');
              } catch (e) {
                show(msg, 'Passkey sign-in did not work. Use your password instead, or try again.');
              }
            });
          }

          var add = document.querySelector('[data-passkey-add]');
          if (add) {
            var box = document.getElementById('passkey-msg');
            if (!supported) { add.disabled = true; show(box, 'This browser does not support passkeys.'); }
            add.addEventListener('click', async function () {
              try {
                var token = add.dataset.token;
                var opts = await postForm('/auth/security/passkeys/options', add.dataset.field, token,
                  { password: document.getElementById('passkey-password').value });
                if (opts.status === 400) { show(box, 'The password is incorrect.'); return; }
                if (!opts.ok) { throw new Error('options'); }
                var cred = await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(await opts.json()) });
                var done = await postJson('/auth/security/passkeys', token,
                  { name: document.getElementById('passkey-name').value, credential: cred.toJSON() });
                if (!done.ok) { throw new Error('register'); }
                window.location.assign('/auth/security?notice=passkeyadded');
              } catch (e) {
                show(box, 'The passkey could not be added.');
              }
            });
          }
        })();
        """;
}
