// /sources: while a board batch is running (data-batch-finished="false" on section#batch-status), fetch the panel
// (data-batch-url) every 5 seconds and replace only that section. Stops when the batch is finished or unknown (no
// data-batch-url), or on a non-200 answer, a redirect or a network error. Without JavaScript the panel's
// 'Refresh status' link reloads the page.
(function () {
  "use strict";
  var interval = 5000;

  function panel() {
    return document.getElementById("batch-status");
  }

  function schedule() {
    var current = panel();
    if (!current || current.getAttribute("data-batch-finished") !== "false" || !current.getAttribute("data-batch-url")) {
      return;
    }
    window.setTimeout(poll, interval);
  }

  function poll() {
    var current = panel();
    if (!current) {
      return;
    }
    fetch(current.getAttribute("data-batch-url"), {
      credentials: "same-origin",
      redirect: "manual",
      cache: "no-store",
      headers: { Accept: "text/html" }
    }).then(function (response) {
      if (response.type === "opaqueredirect" || response.status !== 200) {
        return null;
      }
      return response.text();
    }).then(function (html) {
      if (html === null) {
        return;
      }
      var template = document.createElement("template");
      template.innerHTML = html.trim();
      var next = template.content.querySelector("section#batch-status");
      if (!next) {
        return;
      }
      current.replaceWith(next);
      schedule();
    }).catch(function () {
      // A network error: leave the panel as it is.
    });
  }

  schedule();
})();
