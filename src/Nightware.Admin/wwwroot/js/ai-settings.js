// The AI page's own script (Pages/Ai/Index.cshtml). A file, not inline script: the page's Content-Security-Policy allows
// scripts from this origin only. Without it the page still works: "Find models" reloads it with the LLM's models.
// - Once the LLM's base URL is known, the console asks it for its models (the URL is as the containers reach it, so the
//   browser never calls it) and the model field becomes a list of them, keeping a model already chosen.
// - Once the Type 1 model's URL is known, the console asks the bridge which model it serves, and says so.
(function () {
  "use strict";
  var form = document.getElementById("ai-form");
  if (!form) {
    return;
  }

  var token = form.querySelector("[name='__RequestVerificationToken']");
  var llmKind = form.querySelector("[name='Form.LlmKind']");
  var llmUrl = form.querySelector("[name='Form.LlmUrl']");
  var llmKey = form.querySelector("[name='llmApiKey']");
  var typeOneUrl = form.querySelector("[name='Form.TypeOneUrl']");
  var typeOneKey = form.querySelector("[name='typeOneApiKey']");
  var modelStatus = document.getElementById("model-status");
  var typeOneStatus = document.getElementById("type-one-status");
  var find = document.getElementById("find-models");
  var asked = { llm: 0, typeOne: 0 };

  function ask(slot, kind, url, key, done, status, urlOptional) {
    if ((!url && !urlOptional) || !token) {
      status.textContent = "";
      return;
    }
    var mine = ++asked[slot];
    var data = new FormData();
    data.append("kind", kind);
    data.append("url", url);
    data.append("apiKey", key || "");
    data.append("__RequestVerificationToken", token.value);
    status.textContent = "Asking the service for its models…";
    fetch(form.getAttribute("data-models-url"), {
      method: "POST",
      body: data,
      credentials: "same-origin",
      headers: { Accept: "application/json" },
    })
      .then(function (response) {
        return response.json();
      })
      .then(function (answer) {
        if (mine !== asked[slot]) {
          return;
        }
        if (answer.models && answer.models.length) {
          done(answer.models);
        } else {
          status.textContent = answer.error || "The service listed no models.";
        }
      })
      .catch(function () {
        if (mine === asked[slot]) {
          status.textContent = "The console could not ask the service for its models.";
        }
      });
  }

  function useList(models) {
    var field = form.querySelector("[name='Form.LlmModel']");
    var chosen = field.value;
    var list = document.createElement("select");
    list.name = "Form.LlmModel";
    list.id = field.id;
    var names = models.slice();
    if (chosen && names.indexOf(chosen) < 0) {
      names.unshift(chosen);
    }
    names.forEach(function (name) {
      var option = document.createElement("option");
      option.value = name;
      option.textContent = name;
      list.appendChild(option);
    });
    list.value = chosen && names.indexOf(chosen) >= 0 ? chosen : names[0];
    field.replaceWith(list);
    modelStatus.textContent = models.length === 1 ? "1 model available." : models.length + " models available.";
  }

  function askLlm() {
    var cloud = llmKind.value === "anthropic" || llmKind.value === "gemini";
    if (cloud && !(llmKey && llmKey.value)) {
      modelStatus.textContent = "";
      return;
    }
    ask("llm", llmKind.value, llmUrl.value, llmKey && llmKey.value, useList, modelStatus, cloud);
  }

  function askTypeOne() {
    ask("typeOne", "typesafe", typeOneUrl.value, typeOneKey && typeOneKey.value, function (models) {
      typeOneStatus.textContent = models.length === 1
        ? "This server serves " + models[0] + "."
        : "This server routes between " + models.join(", ") + " by each message's language.";
    }, typeOneStatus);
  }

  // Test: the service as entered classifies a sample phishing message; the answer is shown beside the button.
  Array.prototype.forEach.call(form.querySelectorAll("[data-test]"), function (button) {
    button.addEventListener("click", function (event) {
      event.preventDefault();
      var slot = button.getAttribute("data-test");
      var status = document.getElementById(slot + "-test");
      var data = new FormData(form);
      data.set("slot", slot);
      status.textContent = "Testing…";
      button.disabled = true;
      fetch(button.getAttribute("formaction") || form.getAttribute("data-models-url").replace("Models", "Test"), {
        method: "POST",
        body: data,
        credentials: "same-origin",
        headers: { Accept: "application/json" },
      })
        .then(function (response) {
          return response.json();
        })
        .then(function (answer) {
          status.textContent = answer.message || "No answer.";
        })
        .catch(function () {
          status.textContent = "The console could not run the test.";
        })
        .finally(function () {
          button.disabled = false;
        });
    });
  });

  // Saving: say so on the button while the servers are written (it can take a few seconds), and when the page comes
  // back with errors from a save that did not go through, bring them into view beside the button.
  var save = document.getElementById("save");
  form.addEventListener("submit", function (event) {
    if (event.submitter === save) {
      save.disabled = true;
      save.textContent = "Saving…";
    }
  });
  var outcome = document.getElementById("saved");
  if (outcome && outcome.querySelector(".errors li") && !location.hash) {
    outcome.scrollIntoView({ block: "center" });
  }

  llmKind.addEventListener("change", askLlm);
  llmUrl.addEventListener("change", askLlm);
  if (llmKey) {
    llmKey.addEventListener("change", askLlm);
  }
  typeOneUrl.addEventListener("change", askTypeOne);
  if (find) {
    find.addEventListener("click", function (event) {
      event.preventDefault();
      askLlm();
    });
  }
  askLlm();
  askTypeOne();
})();
