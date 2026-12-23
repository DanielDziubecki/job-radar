// /sources: while a run is pending (data-run-pending="true" on the board section), fetch the board fragment
// (data-board-url) every 5 seconds and replace only that section, so the add/edit form keeps what is typed.
// Stops when no run is pending, or on a non-200 answer, a redirect or a network error. Without JavaScript a
// reload shows the current state.
(function () {
  "use strict";
  var interval = 5000;

  function board() {
    return document.querySelector("section.board");
  }

  function schedule() {
    var current = board();
    if (!current || current.getAttribute("data-run-pending") !== "true" || !current.getAttribute("data-board-url")) {
      return;
    }
    window.setTimeout(poll, interval);
  }

  function poll() {
    var current = board();
    if (!current) {
      return;
    }
    fetch(current.getAttribute("data-board-url"), {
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
      var next = template.content.querySelector("section.board");
      if (!next) {
        return;
      }
      current.replaceWith(next);
      schedule();
    }).catch(function () {
      // A network error: leave the list as it is.
    });
  }

  schedule();
})();
