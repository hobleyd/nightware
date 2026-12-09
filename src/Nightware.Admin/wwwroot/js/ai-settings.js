// The AI page's own script (Pages/Ai/Index.cshtml). A file, not inline script: the page's Content-Security-Policy allows
// scripts from this origin only. Without it the page still works: "Find models" reloads it with the model list.
// - laya-mlx serves one model: its model field is hidden, and the bridge's model is named instead.
// - Once a base URL is known, the console asks the service for its models (the URL is as the containers reach it, so
//   the browser never calls it) and the model field becomes a list of them, keeping a model already chosen.
(function () {
  "use strict";
  var form = document.getElementById("ai-form");
  if (!form) {
    return;
  }

  var kind = form.querySelector("[name='Form.Kind']");
  var url = form.querySelector("[name='Form.Url']");
  var key = form.querySelector("[name='apiKey']");
  var row = document.getElementById("model-row");
  var note = document.getElementById("typesafe-note");
  var status = document.getElementById("model-status");
  var find = document.getElementById("find-models");
  var token = form.querySelector("[name='__RequestVerificationToken']");
  var asked = 0;

  function laya() {
    return kind.value === "typesafe";
  }

  function modelField() {
    return form.querySelector("[name='Form.Model']");
  }

  function showFields() {
    row.hidden = laya();
    note.hidden = !laya();
  }

  function useList(models) {
    var field = modelField();
    var chosen = field.value;
    var list = document.createElement("select");
    list.name = "Form.Model";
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
  }

  function ask() {
    if (!url.value || !token) {
      status.textContent = "";
      return;
    }
    var mine = ++asked;
    var data = new FormData();
    data.append("Form.Kind", kind.value);
    data.append("Form.Url", url.value);
    data.append("apiKey", key ? key.value : "");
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
        if (mine !== asked) {
          return;
        }
        if (answer.models && answer.models.length) {
          if (laya()) {
            note.textContent = "laya-mlx serves one model and needs no model name: this bridge serves " + answer.models[0] + ".";
            status.textContent = "";
          } else {
            useList(answer.models);
            status.textContent = answer.models.length === 1 ? "1 model available." : answer.models.length + " models available.";
          }
        } else {
          status.textContent = answer.error || "The service listed no models.";
        }
      })
      .catch(function () {
        if (mine === asked) {
          status.textContent = "The console could not ask the service for its models.";
        }
      });
  }

  kind.addEventListener("change", function () {
    showFields();
    ask();
  });
  url.addEventListener("change", ask);
  if (find) {
    find.addEventListener("click", function (event) {
      event.preventDefault();
      ask();
    });
  }
  showFields();
  ask();
})();
