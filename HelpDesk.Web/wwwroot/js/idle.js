// Keeps the session alive while someone is working, and signs them out after an hour without activity.
window.helpdeskIdle = (function () {
  var idleMs = 60 * 60 * 1000;
  var pingMs = 5 * 60 * 1000;
  var last = Date.now();
  var lastPing = Date.now();
  var intervalId = null;
  var loggedOut = false;
  var events = ['mousemove', 'keydown', 'click', 'scroll', 'touchstart'];

  function bump() { last = Date.now(); }

  function listen(on) {
    events.forEach(function (ev) {
      if (on) document.addEventListener(ev, bump, { passive: true });
      else document.removeEventListener(ev, bump, { passive: true });
    });
  }

  function stop() {
    if (intervalId !== null) {
      clearInterval(intervalId);
      intervalId = null;
    }
    listen(false);
  }

  return {
    start: function (dotNetHelper, logoutUrl, pingUrl) {
      stop();
      loggedOut = false;
      last = lastPing = Date.now();
      listen(true);
      intervalId = setInterval(async function () {
        if (loggedOut) return;
        var now = Date.now();

        if (now - last < idleMs) {
          // Working in an open page sends no page requests, so without this the session would expire mid-work.
          if (last > lastPing && now - lastPing >= pingMs) {
            lastPing = now;
            try {
              await fetch(pingUrl, { method: 'POST', credentials: 'include', headers: { 'X-Requested-With': 'fetch' } });
            } catch (e) { /* offline: try again later */ }
          }
          return;
        }

        loggedOut = true;
        stop();
        try {
          await fetch(logoutUrl, {
            method: 'POST',
            credentials: 'include',
            headers: { 'X-Requested-With': 'fetch', 'X-Helpdesk-Logout-Reason': 'idle' }
          });
        } catch (e) { /* network failure is acceptable */ }
        try {
          await dotNetHelper.invokeMethodAsync('OnIdleLogout');
        } catch (e) { /* circuit may already be disconnected */ }
      }, 30000);
    },
    stop: stop
  };
})();
