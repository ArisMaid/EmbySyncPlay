(function loadSyncPlayClient() {
    "use strict";
    if (document.querySelector('script[data-syncplay-client="true"]')) {
        return;
    }
    var basePath = "";
    var pathname = (window.location && window.location.pathname) || "";
    var webIndex = pathname.toLowerCase().indexOf("/web/");
    if (webIndex > 0) {
        basePath = pathname.slice(0, webIndex);
    }
    var script = document.createElement("script");
    script.dataset.syncplayClient = "true";
    script.src = basePath + "/SyncPlay/Client.js?v=1.5.10";
    script.onerror = function () {
        if (script.dataset.syncplayFallback) {
            return;
        }
        script.dataset.syncplayFallback = "true";
        script.src = basePath + "/web/configurationpage?name=syncplayclient&v=1.5.10";
    };
    document.head.appendChild(script);
})();
