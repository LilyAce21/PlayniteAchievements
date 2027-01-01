(function () {
    "use strict";

    var isExpanded = false;
    var lastToggleTime = 0;
    var initialized = false;
    var retries = 0;

    function ipc() {
        try { return require("electron").ipcRenderer; } catch (_) { return null; }
    }

    function resetPs5State() {
        var card = document.getElementById("ps5card");
        if (card && card.parentNode) card.parentNode.removeChild(card);
        isExpanded = false;
        window.__ps5Expanded = false;
        document.body.removeAttribute("expanded");
        document.body.removeAttribute("paused");
        var ip = ipc();
        if (ip) { try { ip.send("ps5_tab_hook", false); } catch (_) { } }
    }

    function init() {
        if (initialized) return;

        var payload = window.__san_obj;
        if (!payload || !payload.customisation) {
            if (retries++ < 250) setTimeout(init, 20);
            return;
        }
        if (payload.customisation.preset !== "ps5") { resetPs5State(); return; }
        var bodyPreset = document.body.getAttribute("preset");
        if (bodyPreset && bodyPreset !== "ps5") { resetPs5State(); return; }

        var achcont = document.getElementById("achcont");
        if (!achcont) {
            if (retries++ < 250) setTimeout(init, 20);
            return;
        }

        achcont.__ps5Armed = true;
        initialized = true;
        if (!document.getElementById("ps5card")) createPS5Card();

        var ip = ipc();
        if (ip) {
            ip.on("ps5_toggle_expand", function () { toggleExpand(); });
            ip.send("ps5_tab_hook", true);
            window.addEventListener("beforeunload", function () {
                try { ip.send("ps5_tab_hook", false); } catch (_) { }
            });
        }

        var outer = document.getElementById("outerwrapper");
        if (outer && !outer.__ps5ClickBound) {
            outer.__ps5ClickBound = true;
            outer.addEventListener("click", function () {
                if (!isExpanded) toggleExpand();
            });
        }
    }

    function createPS5Card() {
        var outer = document.getElementById("outerwrapper");
        if (!outer || document.getElementById("ps5card")) return;
        var card = document.createElement("div");
        card.id = "ps5card";
        card.innerHTML = [
            '<div id="ps5card_hero_row">',
            '  <div id="ps5card_icon_wrapper">',
            '    <img id="ps5card_icon" src="" draggable="false">',
            '  </div>',
            '  <div id="ps5card_title_col">',
            '    <div id="ps5card_trophy_icon"></div>',
            '    <div id="ps5card_title"></div>',
            '  </div>',
            '</div>',
            '<div id="ps5card_desc"></div>',
            '<div id="ps5card_progress_section">',
            '  <div id="ps5card_progress_label">Total trophy progress</div>',
            '  <div id="ps5card_progress_row">',
            '    <div id="ps5card_game_box"></div>',
            '    <div id="ps5card_percent_text"></div>',
            '  </div>',
            '</div>',
            '<button id="ps5card_action_btn" type="button">' +
            '<span class="ps5card_key">SHIFT</span>' +
            '<span class="ps5card_key_sep">+</span>' +
            '<span class="ps5card_key ps5card_key--tab">TAB</span></button>'
        ].join("");
        outer.appendChild(card);
        updateExpandLabel();
        var btn = document.getElementById("ps5card_action_btn");
        if (btn) {
            btn.addEventListener("click", function (e) {
                e.preventDefault();
                e.stopPropagation();
                closeNotification();
            });
        }
    }

    function readText(id) {
        var el = document.getElementById(id);
        return el ? (el.textContent || "").trim() : "";
    }

    function toFileUrl(p) {
        p = String(p || "").replace(/\\/g, "/");
        if (!p) return "";
        if (/^file:\/\//i.test(p)) return p;
        if (!/^[A-Za-z]:\//.test(p) && !/^\/\//.test(p)) return "";
        try { return encodeURI("file:///" + p.replace(/^\/+/, "")); } catch (_) { return ""; }
    }

    function customFilesRoot() {
        try {
            var p = decodeURIComponent(new URL(location.href).pathname).replace(/^\/+/, "").replace(/\//g, "\\");
            var i = p.toLowerCase().lastIndexOf("\\notify\\");
            if (i !== -1) return p.slice(0, i);
        } catch (_) { }
        return "";
    }

    function psnIconUrl(appid, title, isPlat) {
        var fs = null;
        try { fs = require("fs"); } catch (_) { return ""; }
        var root = customFilesRoot();
        if (!fs || !root || !appid) return "";
        var dir = require("path").join(require("path").dirname(root), "tbhb_cache", "achicon", String(appid));
        if (!fs.existsSync(dir)) {
            var legacyDir = root + "\\img\\achicon\\" + appid;
            if (fs.existsSync(legacyDir)) dir = legacyDir;
        }
        var file = "";
        if (isPlat) {
            try {
                var meta = JSON.parse(fs.readFileSync(dir + "\\.psn_meta.json", "utf8"));
                file = meta && meta.platinum && meta.platinum.iconFile;
            } catch (_) { }
        } else {
            file = String(title || "").toLowerCase().replace(/[\/\\:*?"<>| ]/g, "_") + ".png";
            if (file === ".png") file = "";
        }
        if (!file) return "";
        var full = dir + "\\" + file;
        if (!fs.existsSync(full)) return "";
        return toFileUrl(full);
    }

    function applyGameIcon(gameBox) {
        if (!gameBox) return;
        var info = window.__san_info || {};
        var cssIcon = "";
        try {
            var v = (window.getComputedStyle(document.documentElement).getPropertyValue("--gameicon") || "").trim();
            var m = v.match(/url\(\s*(['"])(.*?)\1\s*\)/i) || v.match(/url\(\s*([^)]+?)\s*\)/i);
            cssIcon = m ? (m[2] || m[1]) : "";
        } catch (e) {}
        var artIcon = (window.__san_obj && window.__san_obj.gamearticon) || "";
        var isLogoLike = function (u) {
            return /logo|customimgicon|sanlogosquare|\.svg/i.test(String(u || ""));
        };

        var appid = String(info.appid || "");
        var lib = "";
        var seeds = [artIcon, cssIcon];
        for (var si = 0; si < seeds.length; si++) {
            var norm = String(seeds[si] || "").replace(/\\/g, "/");
            var mm = norm.match(/^(.*\/librarycache)\/(\d+)(?:_icon|\/|$)/i);
            if (mm) { lib = mm[1]; if (!appid) appid = mm[2]; break; }
        }
        var libRoots = [];
        if (lib) libRoots.push(lib);
        libRoots.push("C:/Program Files (x86)/Steam/appcache/librarycache",
                      "C:/Program Files/Steam/appcache/librarycache",
                      "D:/SteamLibrary/appcache/librarycache",
                      "E:/Games/SteamLibrary/appcache/librarycache");

        var candidates = [];
        var push = function (path) {
            path = String(path || "");
            if (!path || candidates.indexOf(path) !== -1) return;
            candidates.push(path);
        };
        if (appid) {
            for (var li = 0; li < libRoots.length; li++) {
                push(libRoots[li] + "/" + appid + "_icon.png");
                push(libRoots[li] + "/" + appid + "_icon.jpg");
                push(libRoots[li] + "/" + appid + "/icon.png");
                push(libRoots[li] + "/" + appid + "/icon.jpg");
            }
        }
        if (artIcon && !isLogoLike(artIcon)) push(artIcon);
        push("../img/gameicon.png");
        if (cssIcon && !isLogoLike(cssIcon)) push(cssIcon);
        if (cssIcon) push(cssIcon);

        var i = 0;
        var next = function () {
            if (i >= candidates.length) return;
            var url = candidates[i++];
            var probe = new Image();
            probe.onload = function () {
                var finalUrl = toFileUrl(url) || url;
                gameBox.style.setProperty("background-image", 'url("' + finalUrl + '")', "important");
                gameBox.style.setProperty("background-size", "contain", "important");
                gameBox.style.setProperty("background-position", "center", "important");
                gameBox.style.setProperty("background-repeat", "no-repeat", "important");
            };
            probe.onerror = next;
            probe.src = toFileUrl(url) || url;
        };
        next();
    }

    function populateCardData() {
        updateExpandLabel();
        var info = window.__san_info || {};
        var cardTitle = document.getElementById("ps5card_title");
        var cardDesc = document.getElementById("ps5card_desc");
        var cardIcon = document.getElementById("ps5card_icon");
        var gameBox = document.getElementById("ps5card_game_box");
        var percentText = document.getElementById("ps5card_percent_text");
        var achIconEl = document.getElementById("achicon");

        var title = info.title || readText("title") || "Achievement unlocked";
        if (cardTitle) cardTitle.textContent = title;
        var desc = info.desc || readText("desc") || "";
        if (cardDesc) {
            cardDesc.textContent = desc;
            cardDesc.style.display = desc ? "" : "none";
        }

        /* [USER_MOD:PS5_CARD_MATCH_BANNER] */
        var matchBannerText = function (srcId, dstEl) {
            if (!dstEl) return;
            var srcEl = document.getElementById(srcId);
            if (!srcEl) return;
            var cs = getComputedStyle(srcEl);
            dstEl.style.setProperty("font-size", cs.fontSize, "important");
            dstEl.style.setProperty("font-weight", cs.fontWeight, "important");
            dstEl.style.setProperty("font-family", cs.fontFamily, "important");
            dstEl.style.setProperty("line-height", cs.lineHeight, "important");
        };
        matchBannerText("title", cardTitle);
        matchBannerText("desc", cardDesc);

        if (cardIcon) {
            cardIcon.onerror = function () { this.style.visibility = "hidden"; };
            cardIcon.onload = function () { this.style.visibility = ""; };
            var isPlatCard = !document.body.hasAttribute("set") && (document.body.hasAttribute("plat") || info.type === "plat");
            var src = isPlatCard ? psnIconUrl(info.appid, info.title, true) : "";
            if (!src) src = achIconEl ? String(achIconEl.src || "") : "";
            if (!src) src = String(info.icon || "");
            if (src) {
                cardIcon.src = src;
                if (/^file:|^https?:|^\/|^[A-Za-z]:\//i.test(src)) cardIcon.style.visibility = "";
            }
        }

        var trophyEl = document.getElementById("ps5card_trophy_icon");
        var cust = (window.__san_obj && window.__san_obj.customisation) || {};
        var showDec = true;
        var dec = cust.customicons && cust.customicons.ps5 && cust.customicons.ps5.decoration;
        var cssDec = "";
        try {
            cssDec = String(window.getComputedStyle(document.documentElement)
                .getPropertyValue("--decoration") || "").trim();
        } catch (e) {}
        var mdec = cssDec.match(/url\(\s*(['"])(.*?)\1\s*\)/i) ||
                   cssDec.match(/url\(\s*([^)]+?)\s*\)/i);
        var bannerDec = mdec ? (mdec[2] || mdec[1]) : "";
        var finalDec = bannerDec || dec;
        if (Array.isArray(finalDec)) finalDec = finalDec[0];
        if (trophyEl && showDec && finalDec) {
            trophyEl.style.setProperty("display", "", "important");
            trophyEl.style.setProperty("background-image",
                "url('" + String(finalDec).replace(/\\/g, "/") + "')", "important");
        } else if (trophyEl) {
            trophyEl.style.setProperty("display", "none", "important");
        }

        applyGameIcon(gameBox);
        if (percentText) {
            var pct = null;
            var gp = info.globalprogress;
            if (gp !== undefined && gp !== null && gp !== "") pct = Number(gp);
            if (pct === null && info.total && info.unlockedcount !== undefined && info.unlockedcount !== null) {
                var totalNum = Number(info.total);
                var unlockedNum = Number(info.unlockedcount);
                if (isFinite(totalNum) && totalNum > 0 && isFinite(unlockedNum)) {
                    pct = Math.round((unlockedNum / totalNum) * 100);
                }
            }
            percentText.textContent = (pct !== null && isFinite(pct)) ? Math.round(pct) + "%" : "";
        }
    }

    function closeNotification() {
        try {
            var card = document.getElementById("ps5card");
            if (card) {
                card.style.transition = "opacity 0.16s ease-out";
                card.style.opacity = "0";
            }
            document.body.style.opacity = "0";
            var ip = ipc();
            var id = window.__san_notifyid;
            isExpanded = false;
            window.__ps5Expanded = false;
            document.body.removeAttribute("expanded");
            document.body.removeAttribute("paused");
            setTimeout(function () {
                if (ip) {
                    try { ip.send("ps5_close_notify", id); } catch (_) { }
                    if (id !== undefined && id !== null) {
                        try { ip.send("notifyfinished", id); } catch (_) { }
                    }
                }
                var staleCard = document.getElementById("ps5card");
                if (staleCard && staleCard.parentNode) staleCard.parentNode.removeChild(staleCard);
            }, 160);
        } catch (_) { }
    }

    function applyCardSize(w) {
        var card = document.getElementById("ps5card");
        if (!card || !(w > 0)) return;
        card.style.setProperty("width", w + "px", "important");
        card.style.setProperty("height", (w * 0.7896) + "px", "important");
    }

    function toggleExpand() {
        var now = Date.now();
        if (now - lastToggleTime < 220) return;
        lastToggleTime = now;
        if (!isExpanded) {
            isExpanded = true;
            window.__ps5Expanded = true;
            populateCardData();
            var rect = null;
            try {
                var ach = document.getElementById("achcont");
                if (ach) {
                    var r = ach.getBoundingClientRect();
                    if (r.width > 0 && r.height > 0) rect = { x: r.left, y: r.top, w: r.width, h: r.height };
                }
            } catch (_) { }
            document.body.setAttribute("expanded", "");
            document.body.setAttribute("paused", "");
            // [USER_MOD:PS5_EXPAND_EXTEND]
            try {
                (document.getAnimations ? document.getAnimations() : []).forEach(function (a) {
                    if ((a.animationName || "") !== "animend" || !a.effect || !a.effect.getTiming) return;
                    var t = a.effect.getTiming();
                    var dur = typeof t.duration === "number" ? t.duration : 0;
                    if (dur > 0) a.effect.updateTiming({ duration: dur + 15000 });
                });
            } catch (_) { }
            if (rect) applyCardSize(rect.w);
            var ip = ipc();
            if (ip) { try { ip.send("ps5_expand_bounds", true, rect); } catch (_) { } }
        } else {
            closeNotification();
        }
    }

    var PS5_KEY_ICONS = {
        xbox: ["data:image/png;base64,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", "data:image/png;base64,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"],
        ps: ["data:image/png;base64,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", "data:image/png;base64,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"],
        keyboard: ["data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCA4MCAyOCI+PHRleHQgeD0iMCIgeT0iMjEiIGZvbnQtZmFtaWx5PSJBcmlhbCxzYW5zLXNlcmlmIiBmb250LXNpemU9IjIwIiBmaWxsPSIjZGZlNGU2Ij5TSElGVDwvdGV4dD48L3N2Zz4=", "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZpZXdCb3g9IjAgMCA2MCAyOCI+PHRleHQgeD0iMCIgeT0iMjEiIGZvbnQtZmFtaWx5PSJBcmlhbCxzYW5zLXNlcmlmIiBmb250LXNpemU9IjIwIiBmaWxsPSIjZGZlNGU2Ij5UQUI8L3RleHQ+PC9zdmc+"]
    };

    function expandKeyLabel() {
        try {
            var pads = navigator.getGamepads ? navigator.getGamepads() : [];
            for (var i = 0; i < pads.length; i++) {
                var gp = pads[i];
                if (!gp) continue;
                var id = String(gp.id || gp.displayName || "").toLowerCase();
                if (/dualsense|dualshock|playstation|wireless controller|sony|\bps4\b|\bps5\b/.test(id))
                    return "PS + BULAT";
                if (/xbox|xinput|360|elite|one/.test(id))
                    return "XBOX + B";
            }
        } catch (e) {}
        return "SHIFT + TAB";
    }

    function updateExpandLabel() {
        try {
            var btn = document.getElementById("ps5card_action_btn");
            if (!btn) return;
            var keys = btn.querySelectorAll(".ps5card_key");
            if (keys.length < 2) return;
            var id = "";
            try {
                var pads = navigator.getGamepads ? navigator.getGamepads() : [];
                for (var i = 0; i < pads.length; i++) {
                    if (!pads[i]) continue;
                    id += String(pads[i].id || pads[i].displayName || "") + "|";
                }
            } catch (e) {}
            id = id.toLowerCase();
            var set = "keyboard";
            if (/dualsense|dualshock|playstation|wireless controller|sony|\bps4\b|\bps5\b/.test(id)) set = "ps";
            else if (/xbox|xinput|360|elite/.test(id)) set = "xbox";
            var pair = PS5_KEY_ICONS[set];
            var isGamepad = set !== "keyboard";
            for (var k = 0; k < 2; k++) {
                keys[k].classList.toggle("ps5card_key--gamepad", isGamepad);
                keys[k].classList.toggle("ps5card_key--keyboard", !isGamepad);
                if (isGamepad) {
                    keys[k].innerHTML = '<img class="ps5card_key_img" draggable="false" src="' + pair[k] + '">';
                } else {
                    keys[k].textContent = (k === 0 ? "SHIFT" : "TAB");
                }
            }
        } catch (e) {}
    }

    function watchGamepadHome() {
        var chordActive = false;
        setInterval(function () {
            try {
                var live = initialized && !!document.getElementById("achcont");
                var pads = navigator.getGamepads ? navigator.getGamepads() : [];
                var pad0 = pads[0];
                if (!live) { chordActive = false; return; }
                var guide = false;
                var bBtn = false;
                for (var i = 0; i < pads.length; i++) {
                    var gp = pads[i];
                    if (!gp || !gp.buttons) continue;
                    var guideBtn = gp.buttons[16]; // Guide / Home
                    var b = gp.buttons[1];         // B / Circle
                    if (guideBtn && (guideBtn.pressed || guideBtn.value > 0.5)) guide = true;
                    if (b && (b.pressed || b.value > 0.5)) bBtn = true;
                }
                if (guide && bBtn && !chordActive) {
                    chordActive = true;
                    toggleExpand();
                } else if (!guide || !bBtn) {
                    chordActive = false;
                }
            } catch (e) {
                chordActive = false;
            }
        }, 80);
    }

    function armForNotification() {
        var oldCard = document.getElementById("ps5card");
        if (oldCard && oldCard.parentNode) oldCard.parentNode.removeChild(oldCard);
        initialized = false;
        retries = 0;
        isExpanded = false;
        lastToggleTime = 0;
        window.__ps5Expanded = false;
        document.body.removeAttribute("expanded");
        document.body.removeAttribute("paused");
        var ip = ipc();
        if (ip) { try { ip.send("ps5_tab_hook", false); } catch (_) { } }
        init();
    }

    function watch() {
        init();
        watchGamepadHome();
        var mo = new MutationObserver(function () {
            var ach = document.getElementById("achcont");
            if (ach && !ach.__ps5Armed) {
                        armForNotification();
            }
        });
        mo.observe(document.documentElement, { childList: true, subtree: true });
    }

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", watch);
    } else {
        watch();
    }
})();
