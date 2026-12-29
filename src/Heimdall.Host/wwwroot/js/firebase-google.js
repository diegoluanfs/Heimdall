// Official pinned Firebase SDK. No persistent client-side credentials or refresh tokens.
import { initializeApp } from "https://www.gstatic.com/firebasejs/12.7.0/firebase-app.js";
import { initializeAuth, inMemoryPersistence, browserPopupRedirectResolver, GoogleAuthProvider, signInWithPopup, signOut } from "https://www.gstatic.com/firebasejs/12.7.0/firebase-auth.js";

const form = document.querySelector(".firebase-google");
if (form) {
  const button = form.querySelector("button");
  const status = form.querySelector(".firebase-status");
  try {
    const app = initializeApp({apiKey: form.dataset.apiKey, projectId: form.dataset.projectId,
      appId: form.dataset.appId, authDomain: form.dataset.authDomain});
    const auth = initializeAuth(app, { persistence: inMemoryPersistence, popupRedirectResolver: browserPopupRedirectResolver });
    const provider = new GoogleAuthProvider();
    provider.setCustomParameters({ prompt: "select_account" });
    button.addEventListener("click", async () => {
      button.disabled = true;
      status.textContent = "Aguardando autenticação…";
      try {
        const result = await signInWithPopup(auth, provider);
        const idToken = await result.user.getIdToken(true);
        await signOut(auth);
        form.querySelector("input[name=idToken]").value = idToken;
        form.requestSubmit();
      } catch {
        status.textContent = "Não foi possível autenticar. Confira a janela do Google ou tente novamente.";
        button.disabled = false;
      }
    });
  } catch {
    status.textContent = "O provedor Google não está disponível no momento.";
    button.disabled = true;
  }
}
