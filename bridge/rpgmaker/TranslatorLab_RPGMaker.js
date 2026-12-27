/*:
 * @plugindesc Generic TranslatorLAB bridge for RPG Maker MV/MZ.
 * @author TranslatorLAB
 * @help Installed automatically. It is inert unless EN_CN_LT_PORT is set.
 */

(function (root) {
    "use strict";

    var BATCH_LIMIT = 600;
    var RETRY_DELAY_MS = 5000;
    var CACHE_POLL_MS = 500;
    var MAX_RUNTIME_MISSES = 100000;
    var MAX_RUNTIME_PROGRESS_BYTES = 4 * 1024 * 1024;
    var UI_PROGRESS_DEBOUNCE_MS = 1000;
    var MAX_UI_PROGRESS_RECENT = 64;
    var MAX_ACTIVE_BINDINGS = 4096;
    var MAX_SCREEN_ENTRIES = 64;
    var MAX_SCREEN_TEXT_LENGTH = 50000;
    var MAX_SCREEN_JSON_BYTES = 384 * 1024;
    var PLUGIN_NAME = "TranslatorLab_RPGMaker";

    function canonical(value) {
        return typeof value === "string"
            ? value.replace(/\r\n/g, "\n").replace(/\r/g, "\n").trim()
            : "";
    }

    var unicodeLetters = null;
    try { unicodeLetters = new RegExp("\\p{L}", "u"); }
    catch (error) { /* Older MV runtimes use the explicit script fallback. */ }

    function isText(value) {
        var text = canonical(value);
        return text.length > 0 && (unicodeLetters ? unicodeLetters.test(text)
            : text.toLowerCase() !== text.toUpperCase()
                || /[\u3041-\u3096\u30a1-\u30fa\u3400-\u9fff\uac00-\ud7af\u1100-\u11ff]/.test(text));
    }

    function visibleLetters(text) {
        return canonical(text)
            .replace(/<(?:WordWrap|br|c:[0-9|, ]+)>/gi, "")
            .replace(/(?:\\|\x1b)[A-Za-z]+\[[^\]\r\n]*\]/g, "")
            .replace(/(?:\\|\x1b)n(?![A-Za-z0-9<\[])/gi, "")
            .replace(/(?:\\|\x1b)(?:[.!|^><{}$]|F[BRI]|G\b)/gi, "")
            .replace(/__RPT[A-Za-z0-9_]*__/g, "").trim();
    }

    function languageRoot(value) {
        return String(value || "").toLowerCase().replace(/_/g, "-").split("-")[0];
    }

    function hasSourceLetters(text, source, target) {
        var plain = visibleLetters(text);
        var sourceCode = String(source || "").toLowerCase().replace(/_/g, "-");
        var targetCode = String(target || "").toLowerCase().replace(/_/g, "-");
        source = languageRoot(source);
        if (!plain || sourceCode === targetCode) return false;
        var latin = /[A-Za-z\u00c0-\u024f]/.test(plain);
        var cjk = /[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]/.test(plain);
        if (source === "en") {
            if (!latin || !cjk) return latin;
            // A player name may have been expanded into an English sentence.
            // Keep native Chinese labels and Japanese/Korean text out of en.
            if (/[\u3040-\u30ff\uac00-\ud7af]/.test(plain)) return false;
            var prose = plain.replace(/<[^>\r\n]*>/g, "");
            var han = (prose.match(/[\u3400-\u9fff]/g) || []).length;
            var count = (prose.match(/[A-Za-z\u00c0-\u024f]/g) || []).length;
            return count > Math.max(3, han >= 4 ? Math.max(6, han) : 0);
        }
        if (source === "ru") return /[\u0400-\u052f]/.test(plain) || (latin && !cjk);
        if (source === "ja") return /[\u3040-\u30ff\u3400-\u9fff]/.test(plain) || (latin && !cjk);
        return isText(plain);
    }

    function nameLabel(text) {
        if (typeof text !== "string" || text.length > 512 || !isText(text)) return null;
        var label = /^((?:\s|(?:\\|\x1b)C\[\d+\])*)([^<>\\\x00-\x1f\x7f-\x9f\[\]{}]+?)((?:\s|(?:\\|\x1b)C\[\d+\])*)$/i.exec(text);
        if (!label || !isText(label[2]) || /%\d+|\/|(?:^|\s)www\.|\.(?:png|jpe?g|webp|gif|ogg|wav|mp3|ttf|otf|rpgmvp|rpgmvo)\b/i.test(label[2])) return null;
        return { prefix: label[1], text: label[2], suffix: label[3], name: true };
    }

    function messageNameFrame(text) {
        var match = /(?:\\|\x1b)(?:N[DT]?[1-5CR]?|NAME)<([^<>\r\n]*)>/i.exec(text);
        if (!match || match.index && text[match.index - 1] === "\\") return null;
        var before = text.slice(0, match.index), after = text.slice(match.index + match[0].length);
        var label = nameLabel(match[1]);
        if (label) {
            label.prefix = before + match[0].slice(0, match[0].indexOf("<") + 1) + label.prefix;
            label.suffix += ">" + after;
        }
        var outside = visibleLetters(before + after);
        return { label: label, standalone: !isText(outside) };
    }

    function speakerFromText(text, inherited) {
        var frame = messageNameFrame(text);
        var display = frame ? frame.label ? frame.label.text : "" : canonical(inherited);
        if (display.length > 256 || /[\x00-\x1f\x7f-\x9f]/.test(display)) display = "";
        var key = display.toLowerCase().replace(/\s+/g, "_");
        return {
            key: key.length <= 128 ? key : "",
            display: display
        };
    }

    function framedValue(frame, value) {
        if (!frame || !value) return value;
        if (frame.name && (!canonical(value) || /[<>\\\x00-\x1f\x7f-\x9f\[\]{}]|%\d+/.test(value))) return null;
        return frame.prefix + value + frame.suffix;
    }

    function propertySetter(target, key, expected, isActive, bindingKind, frame) {
        if (!target) return null;
        var original = canonical(expected);
        var setter = function (translation) {
            if (!setter._translatorLabBindingIsCurrent()) return false;
            translation = framedValue(frame, translation);
            if (!translation) return false;
            // A known presentation adapter may consume a control tag after
            // the choice was registered. Do not put that metadata on screen.
            if (setter._enCnConsumedChoiceTag) {
                translation = translation.replace(setter._enCnConsumedChoiceTag, "");
            }
            target[key] = translation;
            if (canonical(target[key]) !== canonical(translation)) return false;
            setter._enCnLastApplied = translation;
            return true;
        };
        setter._translatorLabBindingTarget = target;
        setter._translatorLabBindingKey = String(key);
        setter._translatorLabBindingKind = bindingKind || "ordinary";
        setter._translatorLabBindingActive = isActive || null;
        setter._enCnLastApplied = null;
        setter._translatorLabBindingIsCurrent = function () {
            if (isActive && !isActive()) return false;
            var current = canonical(target[key]);
            var lastApplied = canonical(setter._enCnLastApplied);
            return current === original || (!!lastApplied && current === lastApplied);
        };
        return setter;
    }

    function bindingIsCurrent(setter) {
        if (typeof setter !== "function") return false;
        try {
            if (typeof setter._translatorLabBindingIsCurrent === "function") {
                return setter._translatorLabBindingIsCurrent();
            }
            return !setter._translatorLabBindingActive || setter._translatorLabBindingActive();
        } catch (error) {
            return false;
        }
    }

    function entryIsRegistered(entry) {
        return !!entry && !!entriesByKey && entriesByKey[entryKey(entry)] === entry;
    }

    function pruneEntryBindings(entry) {
        if (!entry || !Array.isArray(entry.bindings)) return 0;
        var before = entry.bindings.length;
        entry.bindings = entry.bindings.filter(bindingIsCurrent);
        var removed = before - entry.bindings.length;
        if (removed > 0 && entryIsRegistered(entry)) {
            activeBindingCountValue = Math.max(0, activeBindingCountValue - removed);
        }
        return removed;
    }

    function pruneAllBindings() {
        if (!entriesByKey) return;
        Object.keys(entriesByKey).forEach(function (key) {
            pruneEntryBindings(entriesByKey[key]);
        });
    }

    function activeBindingCount() {
        return activeBindingCountValue || 0;
    }

    function sameBinding(left, right) {
        if (left === right) return true;
        return !!left && !!right
            && left._translatorLabBindingTarget
            && left._translatorLabBindingTarget === right._translatorLabBindingTarget
            && left._translatorLabBindingKey === right._translatorLabBindingKey;
    }

    function addBinding(entry, setter) {
        if (!entry || typeof setter !== "function") return false;
        pruneEntryBindings(entry);
        for (var index = 0; index < entry.bindings.length; index++) {
            if (sameBinding(entry.bindings[index], setter)) {
                // Replace the closure so an old message/choice generation can
                // never keep writing through a reused slot.
                entry.bindings[index] = setter;
                return false;
            }
        }
        if (activeBindingCount() >= MAX_ACTIVE_BINDINGS) {
            pruneAllBindings();
            if (activeBindingCount() >= MAX_ACTIVE_BINDINGS) return false;
        }
        entry.bindings.push(setter);
        if (entryIsRegistered(entry)) activeBindingCountValue++;
        return true;
    }

    function mergeBindings(target, source) {
        if (!target || !source || target === source) return;
        (source.bindings || []).slice().forEach(function (setter) {
            addBinding(target, setter);
        });
    }

    function makeEntry(kind, text, context, metadata, setter) {
        metadata = metadata || {};
        var entry = {
            kind: kind,
            text: canonical(text),
            context: context,
            speaker_key: metadata.speaker_key || "",
            speaker_display: metadata.speaker_display || "",
            node_id: metadata.node_id || context,
            branch_path: metadata.branch_path || "",
            bindings: []
        };
        addBinding(entry, setter);
        return entry;
    }

    function branchString(branches, depth) {
        var parts = [];
        Object.keys(branches).map(Number).sort(function (a, b) { return a - b; })
            .forEach(function (indent) {
                if (indent < depth && branches[indent]) parts.push(branches[indent]);
            });
        return parts.join("/");
    }

    function blockSpeaker(list, index, header) {
        // YEP also accepts a name on the last 401 of a page. Look only
        // within this contiguous block; never inherit across 102/402 etc.
        var name = header;
        for (; index < list.length && list[index] && Number(list[index].code) === 401; index++) {
            var params = list[index].parameters;
            var frame = params && typeof params[0] === "string" && messageNameFrame(params[0]);
            if (!frame) continue;
            if (!frame.label || name && name !== frame.label.text) return "";
            name = frame.label.text;
        }
        return name;
    }

    function scanEventList(list, fileName, pathPrefix, emit, bind) {
        if (!Array.isArray(list)) return;
        var branches = {};
        var inheritedSpeaker = "";

        list.forEach(function (command, index) {
            if (!command || typeof command !== "object") return;
            var code = Number(command.code || 0);
            var indent = Number(command.indent || 0);
            var parameters = Array.isArray(command.parameters) ? command.parameters : [];

            Object.keys(branches).forEach(function (key) {
                if (Number(key) > indent) delete branches[key];
            });
            if (code === 402) branches[indent] = "choice:" + String(parameters[0]);
            else if (code === 403) branches[indent] = "choice:cancel";
            else if (code === 404) delete branches[indent];
            else if (code === 411) branches[indent] = "if:false";
            else if (code === 412) delete branches[indent];
            else if (code === 111) branches[indent] = "if:true";

            var branchPath = branchString(branches, indent);
            var baseContext = "rpgm:" + fileName + ":" + pathPrefix + "/list/" + index;
            if (code === 101 || code === 320 || code === 324 || code === 325) {
                var field = parameters[code === 101 ? 4 : 1];
                var label = typeof field === "string" && nameLabel(field);
                if (code === 101) inheritedSpeaker = blockSpeaker(list, index + 1, label ? label.text : "");
                if (code === 325 && isText(field)) emit(makeEntry("description", field,
                    baseContext + ":profile", { branch_path: branchPath }, null));
                else if (label) emit(makeEntry("name", label.text,
                    baseContext + ":name", { branch_path: branchPath }, null));
                return;
            }
            if (code === 401) {
                var preceding = list[index - 1] && Number(list[index - 1].code);
                if (preceding !== 101 && preceding !== 401) inheritedSpeaker = blockSpeaker(list, index, "");
                var source = parameters[0];
                if (typeof source !== "string" || !isText(visibleLetters(source))) return;
                var frame = messageNameFrame(source);
                if (frame) {
                    if (frame.label) emit(makeEntry("name", frame.label.text,
                        baseContext + ":name", { branch_path: branchPath }, null));
                    if (frame.standalone) return;
                }
                var speaker = speakerFromText(source, inheritedSpeaker);
                emit(makeEntry("dialogue", source, baseContext + ":dialogue", {
                    speaker_key: speaker.key,
                    speaker_display: speaker.display,
                    branch_path: branchPath
                }, bind ? propertySetter(command.parameters, 0, source) : null));
                return;
            }

            if (code === 102 && Array.isArray(parameters[0])) {
                parameters[0].forEach(function (choice, choiceIndex) {
                    if (!isText(choice)) return;
                    var context = baseContext + ":choice/" + choiceIndex;
                    var choiceBranch = branchPath ? branchPath + "/choice:" + choiceIndex : "choice:" + choiceIndex;
                    emit(makeEntry("menu", choice, context, {
                        branch_path: choiceBranch
                    }, bind ? propertySetter(command.parameters[0], choiceIndex, choice) : null));
                });
                return;
            }

            if (code === 405 && typeof parameters[0] === "string" && isText(visibleLetters(parameters[0]))) {
                emit(makeEntry("dialogue", parameters[0], baseContext + ":scroll", {
                    branch_path: branchPath
                }, bind ? propertySetter(command.parameters, 0, parameters[0]) : null));
            }

            if (code === 356 && typeof parameters[0] === "string") {
                var args = parameters[0].split(" "), commandName = args.shift();
                var text = null;
                if (/^D_TEXT$/i.test(commandName)) {
                    if (args.length > 1 && !isNaN(args[args.length - 1])) args.pop();
                    text = args.join(" ");
                } else if (commandName === "ShowInfo" || commandName === "インフォ表示") text = args[0];
                else if (commandName === "LL_InfoPopupWIndowMV" && args[0] === "showWindow") text = args[1];
                if (isText(visibleLetters(text))) emit(makeEntry("ui", text, baseContext + ":popup",
                    { branch_path: branchPath }, null));
            }
            if (code === 357 && parameters[3] && typeof parameters[3] === "object") {
                scanPluginValue(parameters[3], parameters[0], "parameters", baseContext + ":args", emit);
            }
        });
    }

    function emitField(object, field, context, emit, bind) {
        if (!object || !isText(object[field])) return;
        var normalizedField = String(field || "").toLowerCase();
        var kind = /^rpgm:Actors\.json:/i.test(context) && (normalizedField === "name" || normalizedField === "nickname")
            ? "name"
            : normalizedField === "profile" || normalizedField === "description" || normalizedField === "desc"
                ? "description"
                : "ui";
        emit(makeEntry(kind, object[field], context, {}, bind
            ? propertySetter(object, field, object[field])
            : null));
    }

    function scanDatabaseArray(fileName, document, fields, emit, bind) {
        if (!Array.isArray(document)) return;
        document.forEach(function (item, index) {
            if (!item || typeof item !== "object") return;
            fields.forEach(function (field) {
                emitField(item, field,
                    "rpgm:" + fileName + ":entry/" + index + "/" + field,
                    emit, bind);
            });
        });
    }

    function scanSystemValue(value, path, emit, bind, parent, key) {
        if (typeof value === "string") {
            if (isText(value)) {
                emit(makeEntry("ui", value, "rpgm:System.json:" + path, {}, bind && parent
                    ? propertySetter(parent, key, value)
                    : null));
            }
            return;
        }
        if (!value || typeof value !== "object") return;
        Object.keys(value).forEach(function (childKey) {
            scanSystemValue(value[childKey], path + "/" + childKey, emit, bind, value, childKey);
        });
    }

    function scanDocument(fileName, document, emit, bind, listRegistry) {
        fileName = String(fileName || "unknown.json").replace(/^.*[\\/]/, "");
        var lower = fileName.toLowerCase();

        if (lower === "commonevents.json" && Array.isArray(document)) {
            document.forEach(function (event, index) {
                if (!event || !Array.isArray(event.list)) return;
                var prefix = "common/" + String(event.id == null ? index : event.id);
                if (listRegistry) listRegistry.set(event.list, { file: fileName, path: prefix });
                scanEventList(event.list, fileName, prefix, emit, bind);
            });
            return;
        }

        if (lower === "troops.json" && Array.isArray(document)) {
            document.forEach(function (troop, troopIndex) {
                if (!troop || !Array.isArray(troop.pages)) return;
                troop.pages.forEach(function (page, pageIndex) {
                    if (!page || !Array.isArray(page.list)) return;
                    var prefix = "troop/" + troopIndex + "/page/" + pageIndex;
                    if (listRegistry) listRegistry.set(page.list, { file: fileName, path: prefix });
                    scanEventList(page.list, fileName, prefix, emit, bind);
                });
            });
            return;
        }

        if (/^map\d+\.json$/i.test(fileName) && document && typeof document === "object") {
            emitField(document, "displayName", "rpgm:" + fileName + ":displayName", emit, bind);
            if (Array.isArray(document.events)) {
                document.events.forEach(function (event, eventIndex) {
                    if (!event || !Array.isArray(event.pages)) return;
                    event.pages.forEach(function (page, pageIndex) {
                        if (!page || !Array.isArray(page.list)) return;
                        var prefix = "event/" + eventIndex + "/page/" + pageIndex;
                        if (listRegistry) listRegistry.set(page.list, { file: fileName, path: prefix });
                        scanEventList(page.list, fileName, prefix, emit, bind);
                    });
                });
            }
            return;
        }

        var fieldSets = {
            "actors.json": ["name", "nickname", "profile"],
            "classes.json": ["name"],
            "skills.json": ["name", "description", "message1", "message2"],
            "items.json": ["name", "description"],
            "weapons.json": ["name", "description"],
            "armors.json": ["name", "description"],
            "enemies.json": ["name"],
            "states.json": ["name", "message1", "message2", "message3", "message4"]
        };
        if (lower === "mapinfos.json") return;
        if (lower === "quests.json" && Array.isArray(document)) {
            document.forEach(function (quest, index) {
                if (!quest || typeof quest !== "object") return;
                var prefix = "rpgm:" + fileName + ":entry/" + index + "/";
                ["name", "desc", "description", "title"].forEach(function (key) {
                    if (!/^<[^>]*>$/.test(canonical(quest[key])))
                        emitField(quest, key, prefix + key, emit, false);
                });
                if (!Array.isArray(quest.steps)) return;
                quest.steps.forEach(function (step, stepIndex) {
                    if (Array.isArray(step) && isText(step[0]) && !/^<[^>]*>$/.test(canonical(step[0])))
                        emit(makeEntry("description", step[0], prefix + "steps/" + stepIndex + "/0", {}, null));
                });
            });
            return;
        }
        if (fieldSets[lower]) {
            scanDatabaseArray(fileName, document, fieldSets[lower], emit, bind);
            return;
        }

        if (lower === "system.json" && document && typeof document === "object") {
            ["gameTitle", "currencyUnit"].forEach(function (field) {
                emitField(document, field, "rpgm:System.json:" + field, emit, bind);
            });
            ["armorTypes", "elements", "equipTypes", "skillTypes", "weaponTypes", "terms"]
                .forEach(function (field) {
                    scanSystemValue(document[field], field, emit, bind, document, field);
                });
            return;
        }

        // Custom data files are common in MV/MZ plugins. Only recurse through
        // explicitly display-like field names; scripts, notes, IDs and asset
        // paths remain untouched.
        function scanCustomValue(value, valuePath, parent, key, field) {
            if (typeof value === "string") {
                if (visiblePluginKey(field) && isText(value)) {
                    var kind = /^(?:descriptions?|help|tooltip)$/i.test(field) ? "description" : "ui";
                    emit(makeEntry(kind, value, "rpgm:" + fileName + ":" + valuePath, {}, bind && parent
                        ? propertySetter(parent, key, value)
                        : null));
                }
                return;
            }
            if (Array.isArray(value)) {
                value.forEach(function (item, index) {
                    scanCustomValue(item, valuePath + "/" + index, value, index, field);
                });
                return;
            }
            if (value && typeof value === "object") {
                Object.keys(value).forEach(function (childKey) {
                    scanCustomValue(value[childKey], valuePath + "/" + childKey, value, childKey, childKey);
                });
            }
        }
        scanCustomValue(document, "root", null, "root");
    }

    function extractDocument(fileName, document) {
        var result = [];
        scanDocument(fileName, document, function (entry) {
            result.push({
                kind: entry.kind,
                text: entry.text,
                context: entry.context,
                speaker_key: entry.speaker_key,
                speaker_display: entry.speaker_display,
                node_id: entry.node_id,
                branch_path: entry.branch_path
            });
        }, false, null);
        return result;
    }

    if (typeof process !== "undefined" && process.env
        && process.env.EN_CN_LT_RPGM_TEST === "1") {
        if (typeof module !== "undefined") module.exports = {
            extractDocument: extractDocument,
            extractPluginParameters: extractPluginParameters,
            speakerFromText: speakerFromText,
            canonical: canonical
        };
        return;
    }

    if (typeof process === "undefined" || !process.env) return;
    var port = parseInt(process.env.EN_CN_LT_PORT || "", 10);
    if (!(port >= 1 && port <= 65535)) return;

    var fs;
    var path;
    var net;
    function startupFailure(code, error) {
        var message = code === "web_root_invalid"
            ? "RPG Maker bridge could not locate a valid data/js directory."
            : code === "node_unavailable"
                ? "RPG Maker bridge requires the NW.js Node filesystem and network APIs."
                : "RPG Maker bridge initialization failed. Restart translation after checking the game plugins.";
        var diagnostic = {
            timestamp: new Date().toISOString(), phase: "initialization", code: code,
            errorType: error && /^(?:Error|TypeError|ReferenceError|RangeError|SyntaxError)$/.test(error.name)
                ? error.name : "Error", message: message
        };
        try {
            var diagnosticPath = process.env.EN_CN_LT_RPGM_DIAGNOSTIC_PATH;
            if (!diagnosticPath && process.env.EN_CN_LT_CACHE_PATH && path) {
                diagnosticPath = path.join(path.dirname(process.env.EN_CN_LT_CACHE_PATH),
                    "rpgmaker-bridge-startup-error.log");
            }
            if (fs && path && diagnosticPath && path.isAbsolute(diagnosticPath)) {
                fs.writeFileSync(diagnosticPath, JSON.stringify(diagnostic) + "\n", "utf8");
            }
        } catch (writeError) { /* Console remains available if the diagnostic directory is unwritable. */ }
        if (root.console && typeof root.console.error === "function") {
            root.console.error("TranslatorLAB: " + message);
        }
    }
    try {
        fs = require("fs");
        path = require("path");
        net = require("net");
    } catch (error) {
        startupFailure("node_unavailable", error);
        return;
    }

    function validWebRoot(candidate) {
        if (typeof candidate !== "string" || !path.isAbsolute(candidate)) return null;
        try {
            var resolved = path.resolve(candidate);
            if (fs.statSync(path.join(resolved, "data")).isDirectory()
                && fs.statSync(path.join(resolved, "js")).isDirectory()) return resolved;
        } catch (error) { /* Try the next known NW.js entry point. */ }
        return null;
    }

    function resolveWebRoot() {
        var explicit = process.env.EN_CN_LT_RPGM_WEB_ROOT;
        if (explicit) {
            var trusted = validWebRoot(explicit);
            if (!trusted) throw new Error("Invalid explicit RPG Maker root");
            return trusted;
        }
        var candidates = [];
        // Browser scripts have require/process, but not CommonJS __dirname.
        // NW URLs may be chrome-extension URLs; they are not filesystem paths.
        var nwApi = root.nw;
        if (nwApi && nwApi.App && typeof nwApi.App.startPath === "string") {
            var start = nwApi.App.startPath;
            var main = nwApi.App.manifest && nwApi.App.manifest.main;
            if (typeof main === "string" && !/^[a-z][a-z0-9+.-]*:/i.test(main)
                && !path.isAbsolute(main)) {
                var mainPath = path.resolve(start, main.split(/[?#]/)[0]);
                var relative = path.relative(path.resolve(start), mainPath);
                if (relative !== ".." && relative.indexOf(".." + path.sep) !== 0
                    && !path.isAbsolute(relative)) candidates.push(path.dirname(mainPath));
            }
            candidates.push(start);
        }
        if (process.mainModule && typeof process.mainModule.filename === "string") {
            candidates.push(path.dirname(process.mainModule.filename));
        }
        if (typeof __dirname === "string") candidates.push(path.resolve(__dirname, "..", ".."));
        for (var index = 0; index < candidates.length; index++) {
            var candidate = validWebRoot(candidates[index]);
            if (candidate) return candidate;
        }
        throw new Error("RPG Maker root was not found");
    }

    var sourceLanguage = process.env.EN_CN_LT_SOURCE_LANGUAGE || "en";
    var targetLanguage = process.env.EN_CN_LT_TARGET_LANGUAGE || "zh-CN";
    var cachePath = process.env.EN_CN_LT_CACHE_PATH || "";
    var directoryMode = process.env.EN_CN_LT_DISCOVERY_MODE === "directory";
    var runtimeMissPath = cachePath
        ? path.join(path.dirname(cachePath), "runtime-misses.tsv")
        : "";
    var runtimeProgressPath = cachePath
        ? path.join(path.dirname(cachePath), "runtime-progress.tsv")
        : "";
    var runtimeMissKeys = Object.create(null);
    var runtimeMissCount = 0;
    var webRoot;
    try { webRoot = resolveWebRoot(); }
    catch (error) { startupFailure("web_root_invalid", error); return; }
    var dataRoot = path.join(webRoot, "data");
    var socket = null;
    var connected = false;
    var ready = false;
    var incoming = "";
    var sequence = 0;
    var reconnectTimer = null;
    var retryTimer = null;
    var interactiveRefreshTimer = null;
    var ordinaryRefreshTimer = null;
    var pendingMessageBindings = [];
    var pendingChoiceBindings = [];
    var lastOrdinaryRefreshAt = 0;
    var cachePollTimer = null;
    var cacheState = null;
    var catalog = [];
    var catalogCursor = 0;
    var priority = [];
    var retries = [];
    var entriesByKey = Object.create(null);
    var activeBindingCountValue = 0;
    var entriesByContext = Object.create(null);
    var entriesByText = Object.create(null);
    var databaseLabels = Object.create(null);
    var translations = Object.create(null);
    var cacheEntries = Object.create(null);
    var translationsByText = Object.create(null);
    var translationsAnyKind = Object.create(null);
    var sharedUiTranslations = Object.create(null);
    var uiTemplateTranslations = Object.create(null);
    var translationOutputs = Object.create(null);
    var pendingById = Object.create(null);
    var inflightByKey = Object.create(null);
    var inflightPriorityById = Object.create(null);
    var activeBatch = Object.create(null);
    var activeBatchCount = 0;
    var listRegistry = typeof WeakMap !== "undefined" ? new WeakMap() : null;
    var choicePresentationBindings = typeof WeakMap !== "undefined" ? new WeakMap() : null;
    var uiProgressRegistry = typeof WeakMap !== "undefined" ? new WeakMap() : null;
    var uiProgressFallback = { keys: Object.create(null), count: 0 };
    var activeInterpreter = null;
    var currentMapFile = "Map000.json";
    // Presentation ownership stays outside Game_Message so none of this
    // telemetry or its original text becomes part of the game's saved state.
    var messageScreen = null;
    var reconcilingMessageScreen = false;
    var presentationFrames = [];
    var renderedMessageStates = typeof WeakMap !== "undefined" ? new WeakMap() : null;
    var pendingPresentationBindings = [];
    var visualSurfaces = typeof WeakMap !== "undefined" ? new WeakMap() : null;
    var repaintingSurface = false;
    var messageCommandDepth = 0;
    var messagePageGeneration = 0;
    var messageSnapshotRevision = 0;
    var messageSessionNonce = String(process.pid || 0) + "-"
        + Date.now().toString(36) + "-" + Math.random().toString(36).slice(2);

    function identityContext(kind, context) {
        return String(kind || "").toLowerCase() === "name" ? "" : canonical(context);
    }

    function cacheKey(kind, text, context) {
        var normalizedContext = identityContext(kind, context);
        var normalizedText = canonical(text);
        return normalizedContext
            ? [sourceLanguage, targetLanguage, kind, normalizedContext, normalizedText].join("\x1e")
            : [sourceLanguage, targetLanguage, kind, normalizedText].join("\x1e");
    }

    function entryKey(entry) {
        return [entry.kind, identityContext(entry.kind, entry.context), canonical(entry.text)].join("\x1e");
    }

    function textKey(kind, text) {
        return kind + "\x1e" + canonical(text);
    }

    function appearsTranslated(text) {
        // Japanese source may contain only kanji; target-script presence does
        // not prove that this value was translated. Use actual cache outputs
        // for the configured language pair, including rendered control forms.
        return !!translationOutputs[canonical(text)] || !!translationOutputs[visibleLetters(text)];
    }

    function rememberTranslationOutput(source, value, outputs) {
        var output = canonical(value);
        if (!output || output === canonical(source)) return;
        outputs[output] = true;
        var visible = visibleLetters(output);
        if (visible) outputs[visible] = true;
    }

    function isSourceText(text) {
        return hasSourceLetters(text, sourceLanguage, targetLanguage);
    }

    function cacheFileStamp() {
        if (!cachePath) return null;
        try {
            var info = fs.statSync(cachePath);
            var modified = typeof info.mtimeMs === "number"
                ? info.mtimeMs
                : info.mtime.getTime();
            return String(modified) + ":" + String(info.size);
        } catch (error) {
            return null;
        }
    }

    function readFastCacheRevision() {
        if (!cachePath) return null;
        var handle = null;
        try {
            handle = fs.openSync(cachePath, "r");
            var buffer = Buffer.alloc ? Buffer.alloc(256) : new Buffer(256);
            var count = fs.readSync(handle, buffer, 0, buffer.length, 0);
            var prefix = buffer.toString("ascii", 0, count);
            var match = /^\s*\{\s*"version"\s*:\s*\d+\s*,\s*"revision"\s*:\s*(\d+)\s*,\s*"entries"\s*:/.exec(prefix);
            return match ? match[1] : null;
        } catch (error) {
            return null;
        } finally {
            if (handle !== null) {
                try { fs.closeSync(handle); } catch (closeError) { /* best effort */ }
            }
        }
    }

    function readCacheState() {
        var before = cacheFileStamp();
        if (before === null) return null;
        var revision = readFastCacheRevision();
        var after = cacheFileStamp();
        if (before !== after) return null;
        return { stamp: after, revision: revision };
    }

    function sameCacheState(left, right) {
        return !!left && !!right
            && left.stamp === right.stamp
            && left.revision === right.revision;
    }

    // Core writes numeric UI identities as RuntimeTextTemplate values. Match
    // its bounded brace grammar without eval, but restore only digit runs in
    // the exact observed context. Dialogue and other UI contexts stay exact.
    function parseUiTemplate(value) {
        if (typeof value !== "string" || value.length > MAX_SCREEN_TEXT_LENGTH) return null;
        var parts = [], literal = "", seen = Object.create(null), highest = -1;
        function flush() { if (literal) { parts.push({ literal: literal }); literal = ""; } }
        for (var index = 0; index < value.length;) {
            var character = value[index];
            if ((character === "{" || character === "}") && value[index + 1] === character) {
                literal += character; index += 2; continue;
            }
            if (character === "}") return null;
            if (character !== "{") { literal += character; index++; continue; }
            var match = /^\{(0|[1-9][0-9]{0,3})\}/.exec(value.slice(index));
            if (!match || Number(match[1]) > 4095) return null;
            flush();
            if (parts.length && parts[parts.length - 1].index !== undefined) return null;
            var placeholder = Number(match[1]);
            parts.push({ index: placeholder }); seen[placeholder] = true;
            highest = Math.max(highest, placeholder); index += match[0].length;
        }
        flush();
        for (var expected = 0; expected <= highest; expected++) if (!seen[expected]) return null;
        return { parts: parts, count: highest + 1 };
    }

    function applyUiTemplate(candidate, actual) {
        var captures = [], position = 0;
        for (var index = 0; index < candidate.source.parts.length; index++) {
            var part = candidate.source.parts[index];
            if (part.literal !== undefined) {
                if (actual.slice(position, position + part.literal.length) !== part.literal) return null;
                position += part.literal.length; continue;
            }
            var value = captures[part.index];
            if (value !== undefined) {
                if (actual.slice(position, position + value.length) !== value) return null;
                position += value.length; continue;
            }
            var next = candidate.source.parts[index + 1];
            var end = next ? actual.indexOf(next.literal, position + 1) : actual.length;
            if (end <= position) return null;
            value = actual.slice(position, end);
            if (!/^[0-9]+$/.test(value)) return null;
            captures[part.index] = value; position = end;
        }
        if (position !== actual.length || captures.length !== candidate.source.count) return null;
        var result = candidate.translation.parts.map(function (part) {
            return part.literal !== undefined ? part.literal : captures[part.index];
        }).join("");
        function controls(text) {
            return (text.match(/(?:\\|\x1b)[A-Za-z]+(?:\[[^\]\r\n]*\]|<[^>\r\n]*>)?|(?:\\|\x1b)[{}.!|^><$]|<[^>\r\n]*>/g) || [])
                .map(function (token) { return token.replace(/^\x1b/, "\\"); }).join("\x1f");
        }
        // A reordered placeholder must not turn an icon/colour ID into a
        // quest count, nor introduce an executable native escape sequence.
        return controls(actual) === controls(result) ? result : null;
    }

    function translatedUiTemplate(entry, templates) {
        if (entry.kind !== "ui") return null;
        var candidates = templates[identityContext(entry.kind, entry.context)];
        if (!candidates) return null;
        var value = null;
        for (var index = 0; index < candidates.length; index++) {
            var match = applyUiTemplate(candidates[index], canonical(entry.text));
            if (!match) continue;
            if (value !== null && value !== match) return null;
            value = match;
        }
        return value;
    }

    function buildCacheMaps(values, sharedValues) {
        var nextTranslations = Object.create(null);
        var nextByText = Object.create(null);
        var nextAnyKind = Object.create(null);
        var nextSharedUi = Object.create(null);
        var nextOutputs = Object.create(null);
        var nextEntries = Object.create(null);
        var nextUiTemplates = Object.create(null);
        var fallbackGroups = Object.create(null);
        var sourceGroups = Object.create(null);
        function candidate(kind, source, value, legacy) {
            var key = textKey(kind, source);
            var group = fallbackGroups[key] || (fallbackGroups[key] = { legacy: [], contextual: [] });
            (legacy ? group.legacy : group.contextual).push(value);
            var canonicalSource = canonical(source);
            (sourceGroups[canonicalSource] || (sourceGroups[canonicalSource] = [])).push(value);
        }
        function unique(values) {
            if (!values.length) return null;
            var first = values[0];
            return values.every(function (value) { return value === first; }) ? first : null;
        }
        Object.keys(values).forEach(function (key) {
            var value = values[key];
            if (typeof value !== "string" || !value) return;
            var parts = key.split("\x1e");
            if (parts[2] === "shared_ui") {
                // Keep fixed UI words out of every cross-kind lookup and
                // output index used by dialogue and story choices.
                return;
            }
            if (parts.length === 5 && parts[0] === sourceLanguage && parts[1] === targetLanguage) {
                nextEntries[key] = value;
                rememberTranslationOutput(parts[4], value, nextOutputs);
                nextTranslations[[parts[2], parts[3], parts[4]].join("\x1e")] = value;
                candidate(parts[2], parts[4], value, false);
                if (parts[2] === "ui") {
                    var sourceTemplate = parseUiTemplate(parts[4]);
                    var translationTemplate = parseUiTemplate(value);
                    if (sourceTemplate && sourceTemplate.count && translationTemplate
                        && sourceTemplate.count === translationTemplate.count) {
                        var templateContext = identityContext("ui", parts[3]);
                        var group = nextUiTemplates[templateContext];
                        if (group === undefined) group = nextUiTemplates[templateContext] = [];
                        if (group && group.length < MAX_SCREEN_ENTRIES)
                            group.push({ source: sourceTemplate, translation: translationTemplate });
                        else nextUiTemplates[templateContext] = null;
                    }
                }
            } else if (parts.length === 4 && parts[0] === sourceLanguage && parts[1] === targetLanguage) {
                nextEntries[key] = value;
                rememberTranslationOutput(parts[3], value, nextOutputs);
                candidate(parts[2], parts[3], value, true);
            }
        });
        Object.keys(fallbackGroups).forEach(function (key) {
            var group = fallbackGroups[key];
            // Explicit four-part legacy entries remain general translations.
            // Contextual entries may fill a missing identity only when unanimous.
            var value = unique(group.legacy.length ? group.legacy : group.contextual);
            if (value !== null) nextByText[key] = value;
        });
        Object.keys(sourceGroups).forEach(function (source) {
            var value = unique(sourceGroups[source]);
            if (value !== null) nextAnyKind[source] = value;
        });
        Object.keys(sharedValues || {}).forEach(function (key) {
            var value = sharedValues[key];
            if (typeof value !== "string" || !value) return;
            var parts = key.split("\x1e");
            if (parts.length === 4 && parts[0] === sourceLanguage && parts[1] === targetLanguage
                && parts[2] === "shared_ui") {
                nextSharedUi[canonical(parts[3]).toLowerCase()] = value;
            }
        });
        return { translations: nextTranslations, byText: nextByText, anyKind: nextAnyKind,
            sharedUi: nextSharedUi, uiTemplates: nextUiTemplates, outputs: nextOutputs, entries: nextEntries };
    }

    function readCacheSnapshot() {
        if (!cachePath) return null;
        try {
            var before = readCacheState();
            if (!before) return null;
            var document = JSON.parse(fs.readFileSync(cachePath, "utf8"));
            var after = readCacheState();
            if (!sameCacheState(before, after)) return null;
            var values = document && document.entries;
            if (!values || typeof values !== "object" || Array.isArray(values)) return null;
            var sharedValues = document.sharedUi === undefined ? {} : document.sharedUi;
            if (!sharedValues || typeof sharedValues !== "object" || Array.isArray(sharedValues)) return null;
            if (after.revision !== null) {
                var documentRevision = document.revision;
                if (typeof documentRevision !== "number" || !isFinite(documentRevision)
                    || documentRevision < 0 || Math.floor(documentRevision) !== documentRevision
                    || String(documentRevision) !== after.revision) return null;
            }
            var maps = buildCacheMaps(values, sharedValues);
            maps.state = after;
            return maps;
        } catch (error) {
            // A missing, malformed, or concurrently replaced cache is harmless.
            return null;
        }
    }

    function installCacheSnapshot(snapshot) {
        if (!snapshot) return false;
        translations = snapshot.translations;
        cacheEntries = snapshot.entries;
        translationsByText = snapshot.byText;
        translationsAnyKind = snapshot.anyKind;
        sharedUiTranslations = snapshot.sharedUi;
        uiTemplateTranslations = snapshot.uiTemplates;
        translationOutputs = snapshot.outputs;
        cacheState = snapshot.state;
        return true;
    }

    function loadCache() {
        installCacheSnapshot(readCacheSnapshot());
    }

    function translatedFrom(entry, exact, byText, anyKind, sharedUi, uiTemplates) {
        var text = canonical(entry.text);
        var value = exact[entryKey(entry)]
            || translatedUiTemplate(entry, uiTemplates)
            || byText[textKey(entry.kind, text)];
        if (value) return value;
        // Old databases put every .name under "name". Only a known table
        // label with no actor declaration can use that legacy value. Ordinary
        // windows, dialogue and choices must never borrow an arbitrary kind.
        if (entry.kind === "ui" && databaseLabels[text] && !entriesByText[textKey("name", text)]
            && anyKind[text] && anyKind[text] === byText[textKey("name", text)]) return anyKind[text];
        return null;
    }

    function reloadCacheIfChanged() {
        if (!directoryMode || !cachePath) return false;
        var observed = readCacheState();
        if (!observed || sameCacheState(observed, cacheState)) return false;
        var snapshot = readCacheSnapshot();
        if (!snapshot || sameCacheState(snapshot.state, cacheState)) return false;
        pruneAllBindings();
        var activeChanges = [];
        Object.keys(entriesByKey).forEach(function (key) {
            var entry = entriesByKey[key];
            if (!entry || !entry.bindings || entry.bindings.length === 0) return;
            var previous = translated(entry);
            var next = translatedFrom(entry, snapshot.translations, snapshot.byText, snapshot.anyKind, snapshot.sharedUi, snapshot.uiTemplates);
            if (next && next !== previous) activeChanges.push({ entry: entry, value: next });
        });
        installCacheSnapshot(snapshot);
        var application = {
            messageApplied: 0, choiceApplied: 0, ordinaryApplied: 0,
            messageBindings: [], choiceBindings: [], presentationBindings: []
        };
        activeChanges.forEach(function (change) {
            var result = applyEntry(change.entry, change.value);
            application.messageApplied += result.messageApplied;
            application.choiceApplied += result.choiceApplied;
            application.ordinaryApplied += result.ordinaryApplied;
            application.messageBindings = application.messageBindings.concat(result.messageBindings);
            application.choiceBindings = application.choiceBindings.concat(result.choiceBindings);
            application.presentationBindings = application.presentationBindings.concat(result.presentationBindings);
        });
        scheduleRefresh(application, true);
        return true;
    }

    function translated(entry) {
        var value = translatedFrom(entry, translations, translationsByText, translationsAnyKind, sharedUiTranslations, uiTemplateTranslations);
        // Numeric templates become concrete output at this boundary. Native
        // addCommand may pass that output on to drawTextEx; do not discover
        // the translator's own rendered text as a new auto-language source.
        if (value) rememberTranslationOutput(entry.text, value, translationOutputs);
        return value;
    }

    function recordRuntimeMiss(entry, source) {
        if (!directoryMode || !runtimeMissPath || !entry) return;
        var text = canonical(entry.text);
        if (!text || text.length > 50000) return;
        var key = entry.kind + "\x1f" + text;
        if (runtimeMissKeys[key] || runtimeMissCount >= MAX_RUNTIME_MISSES) return;
        runtimeMissKeys[key] = true;
        runtimeMissCount++;
        try {
            var encoded = Buffer.from(text, "utf8").toString("base64");
            var location = String(source || entry.node_id || entry.context || "rpgmaker-runtime")
                .replace(/[\t\r\n]/g, " ");
            fs.appendFileSync(runtimeMissPath,
                entry.kind + "\t" + encoded + "\t" + location + "\n", "utf8");
        } catch (error) {
            delete runtimeMissKeys[key];
            runtimeMissCount--;
            // Runtime telemetry is best-effort and must never interrupt the game.
        }
    }

    function loadRuntimeMissKeys() {
        if (!directoryMode || !runtimeMissPath) return;
        try {
            if (!fs.existsSync(runtimeMissPath)) return;
            var lines = fs.readFileSync(runtimeMissPath, "utf8").split(/\r?\n/);
            for (var index = 0;
                 index < lines.length && runtimeMissCount < MAX_RUNTIME_MISSES;
                 index++) {
                var parts = lines[index].split("\t", 3);
                if (parts.length < 2) continue;
                var kind = String(parts[0] || "").trim();
                var text = canonical(Buffer.from(parts[1], "base64").toString("utf8"));
                if (!kind || !text) continue;
                var key = kind + "\x1f" + text;
                if (!runtimeMissKeys[key]) {
                    runtimeMissKeys[key] = true;
                    runtimeMissCount++;
                }
            }
        } catch (error) {
            // A partial or oversized prior telemetry file is non-fatal.
        }
    }

    function progressField(value, maximum, rejectControls) {
        var normalized = canonical(value == null ? "" : String(value));
        if (normalized.indexOf("\x00") >= 0 || normalized.length > maximum
            || (rejectControls && /[\x00-\x1f\x7f-\x9f]/.test(normalized))) return null;
        return normalized;
    }

    function recordRuntimeProgress(kind, text, context, location) {
        if (!directoryMode || !runtimeProgressPath
            || (kind !== "dialogue" && kind !== "menu" && kind !== "ui"
                && kind !== "name" && kind !== "description")) return false;
        text = progressField(text, 50000);
        context = progressField(context, 2048);
        location = progressField(location, 512, true);
        if (!text || context === null || !location) return false;
        try {
            var fields = [text, context, location].map(function (value) {
                return Buffer.from(value, "utf8").toString("base64");
            });
            var line = "v1\t" + kind + "\t" + fields.join("\t") + "\n";
            var currentSize = fs.existsSync(runtimeProgressPath)
                ? fs.statSync(runtimeProgressPath).size
                : 0;
            if (currentSize + Buffer.byteLength(line, "utf8") >= MAX_RUNTIME_PROGRESS_BYTES) {
                fs.truncateSync(runtimeProgressPath, 0);
            }
            fs.appendFileSync(runtimeProgressPath, line, "utf8");
            return true;
        } catch (error) {
            return false;
        }
    }

    function ensureMessageScreen(message) {
        if (!message || root.$gameMessage !== message) return null;
        if (!messageScreen || messageScreen.message !== message
            || messageScreen.texts !== message._texts) {
            var previousChoices = messageScreen && messageScreen.message === message
                && messageScreen.choices === message._choices ? messageScreen.choiceEntries : [];
            if (messageScreen && messageScreen.timer) clearTimeout(messageScreen.timer);
            messageScreen = {
                message: message, texts: message._texts, choices: message._choices,
                textEntries: [], choiceEntries: previousChoices, dirty: true, timer: null,
                id: "rpgm:" + messageSessionNonce + ":" + String(++messagePageGeneration)
            };
        } else if (messageScreen.choices !== message._choices) {
            messageScreen.choices = message._choices;
            messageScreen.choiceEntries = [];
            messageScreen.dirty = true;
        }
        return messageScreen;
    }

    function markMessageScreenDirty(screen) {
        if (!screen || screen !== messageScreen) return;
        screen.dirty = true;
        if (messageCommandDepth > 0 || screen.timer) return;
        screen.timer = setTimeout(function () {
            screen.timer = null;
            if (screen !== messageScreen || root.$gameMessage !== screen.message) return;
            try { flushMessageScreen(false); } catch (error) { /* telemetry is non-fatal */ }
        }, 0);
    }

    function messageScreenEntry(entry, setter) {
        return { entry: entry, setter: setter };
    }

    function messageFrame(value, command) {
        if (/^\s*<WordWrap>\s*$/i.test(value)) return { text: "" };
        var speaker = messageNameFrame(value);
        // A variable-only or otherwise opaque box belongs to the engine.
        // Its resolved, visible text can still reach Window_NameBox.
        if (speaker && speaker.standalone) return speaker.label || { text: "" };
        // YEP addText prepends this token only when word wrap is enabled.
        // Keep author-supplied tags in the source and strip just the extra
        // token when the interpreter verifies the exact underlying line.
        var wrap = /^(\s*<WordWrap>\s*)([\s\S]*?)(\s*)$/i.exec(value);
        if (wrap && command && command.parameters && canonical(command.parameters[0]) === wrap[2])
            return { prefix: wrap[1], text: wrap[2], suffix: wrap[3] };
        return null;
    }

    function reconcileMessageScreen(screen) {
        if (!screen || reconcilingMessageScreen) return;
        reconcilingMessageScreen = true;
        try {
            function reconcile(slots, bindings, kind, bindingKind) {
                slots = Array.isArray(slots) ? slots : [];
                if (bindings.length !== slots.length) screen.dirty = true;
                bindings.length = slots.length;
                slots.forEach(function (value, index) {
                    var previous = bindings[index];
                    if (previous && bindingIsCurrent(previous.setter)) return;
                    if (previous) screen.dirty = true;
                    bindings[index] = null;
                    if (typeof value !== "string") return;
                    // Plugins may replace or mutate the real presentation slots
                    // without calling add/setChoices. The actual value is the
                    // authority; an old database text match is not provenance.
                    var frame = kind === "dialogue" ? messageFrame(value, null) : null;
                    var source = canonical(frame ? frame.text : value);
                    if (!isSourceText(source) || appearsTranslated(source)) return;
                    var role = frame && frame.name ? "name" : kind;
                    var context = presentationContext(role, source);
                    var message = screen.message;
                    var setter = propertySetter(slots, index, value, function () {
                        return root.$gameMessage === message
                            && (kind === "menu" ? message._choices : message._texts) === slots;
                    }, role === "name" ? "nameBox" : bindingKind, frame);
                    var speaker = role === "dialogue" ? speakerFromText(source, "") : {};
                    var entry = makeEntry(role, source, context, {
                        speaker_key: speaker.key, speaker_display: speaker.display,
                        branch_path: kind === "menu" ? "choice:" + index : ""
                    }, setter);
                    entry = queueVisible(entry, true);
                    if (entry && role === "name") recordUiProgressOnce(message, entry);
                    if (entry) bindings[index] = messageScreenEntry(entry, setter);
                    screen.dirty = true;
                });
            }
            reconcile(screen.texts, screen.textEntries, "dialogue", "message");
            reconcile(screen.choices, screen.choiceEntries, "menu", "choice");
        } finally { reconcilingMessageScreen = false; }
    }

    function flushMessageScreen(force) {
        var screen = ensureMessageScreen(root.$gameMessage);
        reconcileMessageScreen(screen);
        if (!screen || (!screen.dirty && !force)) return false;
        if (screen.timer) {
            clearTimeout(screen.timer);
            screen.timer = null;
        }
        var entries = [];
        var textLength = 0;
        var invalid = false;
        var renderedBinding = screen.renderedBinding;
        var visibleTextBindings = renderedBinding && bindingIsCurrent(renderedBinding.setter)
            ? [renderedBinding] : screen.textEntries;
        var pageSpeaker = "";
        if (screen.textEntries.length <= MAX_SCREEN_ENTRIES) {
            screen.textEntries.some(function (binding) {
                if (!binding || !bindingIsCurrent(binding.setter)) return false;
                // Static events have already checked the 101 + 401 scope.
                if (binding.entry.context.indexOf("rpgm:runtime:") !== 0) return false;
                var display = binding.entry.kind === "name" ? binding.entry.text : binding.entry.speaker_display;
                if (!display) return false;
                if (pageSpeaker && display !== pageSpeaker) { pageSpeaker = ""; return true; }
                pageSpeaker = display;
                return false;
            });
        }
        visibleTextBindings.concat(screen.choiceEntries).forEach(function (binding) {
            if (!binding || !bindingIsCurrent(binding.setter)) return;
            var entry = binding.entry;
            // v2 snapshots carry dialogue/choices only. A standalone YEP
            // box has a separate name capture and can label following lines.
            if (entry.kind === "name") return;
            var inherited = entry.kind === "dialogue" && pageSpeaker && !entry.speaker_display
                && entry.context.indexOf("rpgm:runtime:") === 0
                ? speakerFromText("", pageSpeaker) : null;
            var text = progressField(entry.text, MAX_SCREEN_TEXT_LENGTH);
            var context = progressField(entry.context, 2048);
            var location = progressField(entry.node_id || entry.context, 512, true);
            var speakerKey = progressField(inherited ? inherited.key : entry.speaker_key || "", 128, true);
            var speakerDisplay = progressField(inherited ? inherited.display : entry.speaker_display || "", 256, true);
            if (!text || context === null || !location || location.indexOf("rpgm:") !== 0
                || speakerKey === null || speakerDisplay === null) {
                invalid = true;
                return;
            }
            textLength += text.length;
            entries.push({ kind: entry.kind, text: text, context: context, location: location,
                speaker_key: speakerKey, speaker_display: speakerDisplay });
        });
        if (invalid || entries.length > MAX_SCREEN_ENTRIES || textLength > MAX_SCREEN_TEXT_LENGTH) {
            status("RPG Maker 当前消息页超出完整快照限制；原文保留，未提交残缺消息页。");
            entries = [];
        }
        var snapshot = {
            screen_id: screen.id, screen_revision: ++messageSnapshotRevision, entries: entries
        };
        var packet = { type: "capture_screen", id: String(++sequence),
            screen_id: snapshot.screen_id, screen_revision: snapshot.screen_revision,
            entries: snapshot.entries };
        var json = JSON.stringify(snapshot);
        // The receiver bounds the complete socket JSON, including type/id.
        // Count and send the same packet so neither channel accepts a page
        // that the other channel rejects at the shared byte boundary.
        if (Buffer.byteLength(JSON.stringify(packet), "utf8") > MAX_SCREEN_JSON_BYTES) {
            status("RPG Maker 当前消息页超出完整快照限制；原文保留，未提交残缺消息页。");
            snapshot.entries = [];
            packet.entries = snapshot.entries;
            json = JSON.stringify(snapshot);
        }
        // Both channels carry the same complete, bounded snapshot. Never
        // degrade it into individual dialogue anchors or truncate its entries.
        send(packet);
        if (directoryMode && runtimeProgressPath) {
            try {
                var line = "v2\tscreen\t" + Buffer.from(json, "utf8").toString("base64") + "\n";
                var currentSize = fs.existsSync(runtimeProgressPath) ? fs.statSync(runtimeProgressPath).size : 0;
                if (currentSize + Buffer.byteLength(line, "utf8") >= MAX_RUNTIME_PROGRESS_BYTES)
                    fs.truncateSync(runtimeProgressPath, 0);
                fs.appendFileSync(runtimeProgressPath, line, "utf8");
            } catch (error) { /* a socket snapshot remains available on file failure */ }
        }
        screen.dirty = false;
        return true;
    }

    function pruneUiProgressState(state, now) {
        var oldestKey = null;
        var oldestAt = Infinity;
        Object.keys(state.keys).forEach(function (key) {
            var seenAt = state.keys[key];
            if (now - seenAt >= UI_PROGRESS_DEBOUNCE_MS) {
                delete state.keys[key];
                state.count--;
                return;
            }
            if (seenAt < oldestAt) {
                oldestAt = seenAt;
                oldestKey = key;
            }
        });
        if (state.count >= MAX_UI_PROGRESS_RECENT && oldestKey !== null) {
            delete state.keys[oldestKey];
            state.count--;
        }
    }

    function recordUiProgressOnce(target, entry) {
        if (!entry) return false;
        var identity = [entry.kind, canonical(entry.context), canonical(entry.text)].join("\x1f");
        var seen = null;
        if (uiProgressRegistry && target && (typeof target === "object" || typeof target === "function")) {
            seen = uiProgressRegistry.get(target);
            if (!seen) {
                seen = { keys: Object.create(null), count: 0 };
                uiProgressRegistry.set(target, seen);
            }
        } else {
            seen = uiProgressFallback;
        }
        var now = typeof Date.now === "function" ? Date.now() : new Date().getTime();
        var previous = seen.keys[identity];
        if (typeof previous === "number" && now - previous < UI_PROGRESS_DEBOUNCE_MS) {
            // Keep extending the short debounce window while this value is
            // continuously drawn. It can be reported again after leaving the
            // screen long enough, rather than being suppressed for the life of
            // a reused RPG Maker window.
            seen.keys[identity] = now;
            return false;
        }
        if (typeof previous !== "number") {
            pruneUiProgressState(seen, now);
            seen.count++;
        }
        seen.keys[identity] = now;
        var fileReported = recordRuntimeProgress(
                entry.kind, entry.text, entry.context,
                entry.node_id || entry.context || "rpgmaker-visible-ui");
        // The socket and file describe one visible observation. Repainting a
        // HUD each frame must not create a separate foreground capture stream.
        var socketReported = !translated(entry) && directoryMode ? capture(entry) : false;
        if (fileReported || socketReported) return true;
        if (typeof previous === "number") {
            seen.keys[identity] = previous;
        } else {
            delete seen.keys[identity];
            seen.count--;
        }
        return false;
    }

    function applyEntry(entry, value) {
        var result = {
            total: 0, applied: 0, failed: 0,
            messageApplied: 0, choiceApplied: 0, ordinaryApplied: 0,
            messageBindings: [], choiceBindings: [], presentationBindings: []
        };
        if (!entry || !value) return result;
        var bindings = entry.bindings.slice();
        entry.bindings.length = 0;
        if (entryIsRegistered(entry)) {
            activeBindingCountValue = Math.max(0, activeBindingCountValue - bindings.length);
        }
        result.total = bindings.length;
        bindings.forEach(function (setter) {
            if (!bindingIsCurrent(setter)) return;
            try {
                if (setter(value) === false) return;
                result.applied++;
                if (setter._translatorLabBindingKind === "message") {
                    result.messageApplied++;
                    result.messageBindings.push(setter);
                } else if (setter._translatorLabBindingKind === "choice") {
                    result.choiceApplied++;
                    result.choiceBindings.push(setter);
                } else if (setter._translatorLabBindingKind === "presentation") {
                    result.presentationBindings.push(setter);
                } else if (setter._translatorLabBindingKind !== "nameBox") {
                    result.ordinaryApplied++;
                }
            } catch (error) {
                result.failed++;
            }
            if (bindingIsCurrent(setter)) addBinding(entry, setter);
        });
        return result;
    }

    function register(entry) {
        if (!entry || !isSourceText(entry.text) || appearsTranslated(entry.text)) return null;
        if (entry.kind === "ui" && /^rpgm:(?:Classes|Skills|Items|Weapons|Armors|Enemies|States|Quests)\.json:entry\/\d+\/name$/i.test(entry.context))
            databaseLabels[entry.text] = true;
        var key = entryKey(entry);
        var existing = entriesByKey[key];
        if (existing) {
            mergeBindings(existing, entry);
            if (existing !== entry) applyEntry(existing, translated(existing));
            return existing;
        }
        entriesByKey[key] = entry;
        activeBindingCountValue += entry.bindings.length;
        entriesByContext[entry.context] = entry;
        if (!entriesByText[textKey(entry.kind, entry.text)]) {
            entriesByText[textKey(entry.kind, entry.text)] = entry;
        }
        if (!directoryMode) catalog.push(entry);
        applyEntry(entry, translated(entry));
        return entry;
    }

    function send(message) {
        if (!connected || !socket || socket.destroyed) return false;
        try {
            socket.write(JSON.stringify(message) + "\n");
            return true;
        } catch (error) {
            return false;
        }
    }

    function status(text) {
        send({ type: "bridge_status", id: "0", kind: "status", text: text });
    }

    function capture(entry) {
        return send({
            type: "capture", id: String(++sequence), kind: entry.kind,
            text: entry.text, context: entry.context,
            speaker_key: entry.speaker_key, speaker_display: entry.speaker_display,
            node_id: entry.node_id, branch_path: entry.branch_path
        });
    }

    function requestEntry(entry, requestPriority) {
        requestPriority = requestPriority === "live" ? "live" : "background";
        var background = requestPriority === "background";
        var cached = translated(entry);
        if (cached) {
            applyEntry(entry, cached);
            return null;
        }
        if (directoryMode) {
            recordRuntimeMiss(entry, entry.node_id || entry.context || "rpgmaker-runtime");
            return null;
        }
        var key = entryKey(entry);
        var existingId = inflightByKey[key];
        if (existingId) {
            if (!background && inflightPriorityById[existingId] !== "live") {
                var promoted = send({
                    type: "lookup_priority", id: existingId, kind: entry.kind,
                    text: entry.text, context: entry.context, priority: "live"
                });
                if (promoted) inflightPriorityById[existingId] = "live";
            }
            if (background && !activeBatch[existingId]) {
                activeBatch[existingId] = true;
                activeBatchCount++;
            }
            return existingId;
        }
        var id = String(++sequence);
        var message = {
            type: "lookup", id: id, kind: entry.kind, text: entry.text,
            context: entry.context, speaker_key: entry.speaker_key,
            speaker_display: entry.speaker_display, node_id: entry.node_id,
            branch_path: entry.branch_path, priority: requestPriority
        };
        if (!send(message)) return null;
        pendingById[id] = entry;
        inflightByKey[key] = id;
        inflightPriorityById[id] = requestPriority;
        if (background) {
            activeBatch[id] = true;
            activeBatchCount++;
        }
        return id;
    }

    function nextEntry() {
        var now = Date.now();
        while (priority.length) {
            var urgent = priority.shift();
            if (!translated(urgent)) return { entry: urgent, priority: "live" };
        }
        for (var retryIndex = 0; retryIndex < retries.length; retryIndex++) {
            if (retries[retryIndex].retryAt <= now) {
                var retry = retries.splice(retryIndex, 1)[0];
                return { entry: retry.entry, priority: retry.priority };
            }
        }
        while (catalogCursor < catalog.length) {
            var entry = catalog[catalogCursor++];
            if (!translated(entry)) return { entry: entry, priority: "background" };
        }
        return null;
    }

    function scheduleRetryPump() {
        if (retryTimer || !retries.length) return;
        var nextTime = retries.reduce(function (minimum, item) {
            return Math.min(minimum, item.retryAt);
        }, retries[0].retryAt);
        retryTimer = setTimeout(function () {
            retryTimer = null;
            pumpBackground();
        }, Math.max(50, nextTime - Date.now()));
    }

    function pumpBackground() {
        if (!ready || activeBatchCount > 0) return;
        var submitted = 0;
        while (submitted < BATCH_LIMIT) {
            var work = nextEntry();
            if (!work) break;
            if (requestEntry(work.entry, work.priority)) submitted++;
        }
        if (submitted > 0) {
            status("RPG Maker 后台批次已提交 " + submitted + " 条；等待本批返回后自动继续。");
        } else if (catalogCursor >= catalog.length && retries.length === 0) {
            status("RPG Maker 全量文本已扫描完毕；未缓存文本均已完成。");
        } else {
            scheduleRetryPump();
        }
    }

    function scheduleRefresh(application, refreshWindows) {
        application = application || {};
        pendingMessageBindings = pendingMessageBindings.concat(application.messageBindings || []);
        pendingChoiceBindings = pendingChoiceBindings.concat(application.choiceBindings || []);
        pendingPresentationBindings = pendingPresentationBindings.concat(application.presentationBindings || []);
        if ((pendingMessageBindings.length || pendingChoiceBindings.length || pendingPresentationBindings.length)
            && !interactiveRefreshTimer) {
            interactiveRefreshTimer = setTimeout(function () {
                interactiveRefreshTimer = null;
                var messageBindings = pendingMessageBindings;
                var choiceBindings = pendingChoiceBindings;
                var presentationBindings = pendingPresentationBindings;
                pendingMessageBindings = [];
                pendingChoiceBindings = [];
                pendingPresentationBindings = [];
                presentationBindings.forEach(function (setter) {
                    if (!bindingIsCurrent(setter) || typeof setter._enCnRedraw !== "function") return;
                    try { setter._enCnRedraw(); } catch (error) { /* native surface remains available */ }
                });
                function remainsActive(setter) {
                    try {
                        return !setter._translatorLabBindingActive || setter._translatorLabBindingActive();
                    } catch (error) {
                        return false;
                    }
                }
                var restartMessage = messageBindings.some(remainsActive);
                var refreshChoices = choiceBindings.some(remainsActive);
                try {
                    var scene = root.SceneManager && root.SceneManager._scene;
                    var messageWindow = scene && scene._messageWindow;
                    var scrollWindow = scene && scene._scrollTextWindow;
                    if (restartMessage && (messageWindow || scrollWindow) && root.$gameMessage
                        && root.$gameMessage.hasText()) {
                        if (scrollWindow && typeof root.$gameMessage.scrollMode === "function"
                            && root.$gameMessage.scrollMode() && scrollWindow._text != null
                            && typeof scrollWindow.refresh === "function") {
                            var origin = scrollWindow.origin;
                            var originX = origin && origin.x;
                            var originY = origin && origin.y;
                            scrollWindow._text = root.$gameMessage.allText();
                            try { scrollWindow.refresh(); }
                            finally {
                                // Native MV/MZ refresh resets origin to -height.
                                // Repaint the current scroll without replaying it.
                                if (origin) { origin.x = originX; origin.y = originY; }
                            }
                        } else if (messageWindow && !(typeof root.$gameMessage.scrollMode === "function"
                            && root.$gameMessage.scrollMode())) {
                            var rendered = renderedMessageStates && renderedMessageStates.get(messageWindow);
                            if (renderedMessageOwnerIsCurrent(messageWindow, rendered)) {
                                rendered.paintLines = true;
                                paintResolvedMessage(messageWindow, rendered);
                            } else if (!rendered) {
                                messageWindow._textState = null;
                                messageWindow.startMessage();
                            }
                        }
                    }
                    var choiceWindow = messageWindow && (messageWindow._choiceWindow || messageWindow._choiceListWindow)
                        || scene && scene._choiceListWindow;
                    if (refreshChoices && choiceWindow
                        && typeof choiceWindow.refresh === "function") choiceWindow.refresh();
                } catch (error) {
                    // Interactive refresh is best-effort; translated data remains applied.
                }
            }, 0);
        }
        if (!refreshWindows || !application.ordinaryApplied || ordinaryRefreshTimer) return;
        var elapsed = Date.now() - lastOrdinaryRefreshAt;
        var delay = Math.max(0, CACHE_POLL_MS - elapsed);
        ordinaryRefreshTimer = setTimeout(function () {
            ordinaryRefreshTimer = null;
            lastOrdinaryRefreshAt = Date.now();
            try {
                var scene = root.SceneManager && root.SceneManager._scene;
                var messageWindow = scene && scene._messageWindow;
                var choiceWindow = messageWindow && (messageWindow._choiceWindow || messageWindow._choiceListWindow)
                    || scene && scene._choiceListWindow;
                    var scrollWindow = scene && scene._scrollTextWindow;
                var children = scene && scene._windowLayer && scene._windowLayer.children;
                    if (children) children.forEach(function (window) {
                        if (window !== messageWindow && window !== choiceWindow && window !== scrollWindow
                        && typeof window.refresh === "function") window.refresh();
                });
            } catch (error) {
                // Ordinary redraw is best-effort and throttled independently.
            }
        }, delay);
    }

    function handleResponse(message) {
        if (!message || (message.type !== "translation" && message.type !== "translation_failed")) return;
        var id = String(message.id || "");
        var entry = pendingById[id];
        if (!entry || message.kind !== entry.kind || canonical(message.text) !== entry.text
            || canonical(message.context) !== canonical(entry.context)) return;
        delete pendingById[id];
        delete inflightByKey[entryKey(entry)];
        var requestPriority = inflightPriorityById[id] || "background";
        delete inflightPriorityById[id];
        if (activeBatch[id]) {
            delete activeBatch[id];
            activeBatchCount--;
        }
        if (message.type === "translation" && canonical(message.translation).length > 0) {
            rememberTranslationOutput(entry.text, message.translation, translationOutputs);
            translations[entryKey(entry)] = message.translation;
            // A live response must use the same ambiguity rules as disk snapshots.
            cacheEntries[cacheKey(entry.kind, entry.text, entry.context)] = message.translation;
            var liveMaps = buildCacheMaps(cacheEntries, {});
            translationsByText = liveMaps.byText;
            translationsAnyKind = liveMaps.anyKind;
            var application = applyEntry(entry, message.translation);
            send({
                type: "translation_applied", id: id, kind: entry.kind,
                text: entry.text, context: entry.context,
                status: application.applied > 0
                    ? "applied"
                    : (application.failed > 0 ? "failed" : "unbound"),
                applied: application.applied,
                total: application.total,
                failed: application.failed,
                reason: application.applied > 0
                    ? "applied"
                    : (application.failed > 0
                        ? "set_text_failed"
                        : (requestPriority === "background" ? "cache" : "stale"))
            });
            scheduleRefresh(application, true);
        } else {
            retries.push({
                entry: entry,
                retryAt: Date.now() + RETRY_DELAY_MS,
                priority: requestPriority
            });
        }
        if (activeBatchCount === 0) pumpBackground();
    }

    function resetForReconnect() {
        pendingById = Object.create(null);
        inflightByKey = Object.create(null);
        inflightPriorityById = Object.create(null);
        activeBatch = Object.create(null);
        activeBatchCount = 0;
        catalogCursor = 0;
        retries = [];
        uiProgressRegistry = typeof WeakMap !== "undefined" ? new WeakMap() : null;
        uiProgressFallback = { keys: Object.create(null), count: 0 };
        ready = true;
        if (directoryMode) {
            status("RPG Maker 增量目录译库已连接；未译原文可继续游玩，新译文发布后会安全热载。");
            try { flushMessageScreen(true); } catch (error) { /* retain the game on telemetry failure */ }
            return;
        }
        status("RPG Maker 桥已连接；共扫描 " + catalog.length + " 条，开始每批最多600条连续翻译。");
        pumpBackground();
        try { flushMessageScreen(true); } catch (error) { /* retain the game on telemetry failure */ }
    }

    function processLine(line) {
        if (!line) return;
        try {
            var message = JSON.parse(line);
            if (message.type === "bridge_reset") resetForReconnect();
            else handleResponse(message);
        } catch (error) {
            // Ignore a malformed line; TCP framing resumes at the next newline.
        }
    }

    function connect() {
        if (socket && !socket.destroyed) return;
        socket = net.createConnection({ host: "127.0.0.1", port: port });
        socket.setEncoding("utf8");
        socket.on("connect", function () {
            connected = true;
            ready = false;
            send({ type: "bridge_hello", pid: process.pid });
        });
        socket.on("data", function (chunk) {
            incoming += chunk;
            var newline;
            while ((newline = incoming.indexOf("\n")) >= 0) {
                var line = incoming.slice(0, newline);
                incoming = incoming.slice(newline + 1);
                processLine(line);
            }
        });
        socket.on("error", function () { /* close schedules reconnect */ });
        socket.on("close", function () {
            connected = false;
            ready = false;
            socket = null;
            if (!reconnectTimer) reconnectTimer = setTimeout(function () {
                reconnectTimer = null;
                connect();
            }, 250);
        });
    }

    function scanFiles() {
        var files;
        try {
            files = fs.readdirSync(dataRoot).filter(function (name) { return /\.json$/i.test(name); });
        } catch (error) {
            return;
        }
        var priorityOrder = ["CommonEvents.json", "Troops.json", "Actors.json", "Classes.json",
            "Skills.json", "Items.json", "Weapons.json", "Armors.json", "Enemies.json",
            "States.json", "System.json", "MapInfos.json"];
        files.sort(function (a, b) {
            var ai = priorityOrder.indexOf(a);
            var bi = priorityOrder.indexOf(b);
            if (ai >= 0 || bi >= 0) return (ai < 0 ? 999 : ai) - (bi < 0 ? 999 : bi);
            var am = /^Map(\d+)\.json$/i.exec(a);
            var bm = /^Map(\d+)\.json$/i.exec(b);
            if (am && bm) return Number(am[1]) - Number(bm[1]);
            return a.localeCompare(b);
        });
        files.forEach(function (name) {
            try {
                var document = JSON.parse(fs.readFileSync(path.join(dataRoot, name), "utf8"));
                scanDocument(name, document, register, false, null);
            } catch (error) {
                // One custom/broken data file must not stop the rest of the game.
            }
        });
    }

    function visiblePluginKey(key) {
        var normalized = String(key || "").toLowerCase().replace(/:[a-z]+$/i, "").replace(/[\s_-]+/g, "");
        // Exact display keys only. A substring ban on "script" also rejects
        // the visible "description" and "descriptions" fields.
        return /^(title|titleforlist|displayname|recipename|tasks?|descriptions?|text|message|help|tooltip|caption|label|header|prompt|info|objectives?|emptylisttext|menucommandtext|buttontext|commandtext)$/.test(normalized);
    }

    function pluginFieldKind(plugin, key, path) {
        if (typeof key !== "string" || key.length > 200) return null;
        if (/^FTKR_CSS_/i.test(plugin) && /\/statusList(?:\/|$)/i.test(path)) return null;
        var field = key.toLowerCase().replace(/:(?:str|struct|string|note|array)$/, "").replace(/[\s_:-]+/g, "");
        if (/^speaker(?:name)?$/.test(field)) return "name";
        if (visiblePluginKey(field) || /^(?:command|option|spot|travel|erosta|end)name$|displayname$/.test(field)
            || /^(?:battlevoicenameatoption|greedcommand|goldoverlap|displaygetsp|オプション名称)$/.test(field)
            || /^CBR_/.test(plugin) && /^txtsubject\d+$/.test(field)
            || plugin === "NYA_InfoMenuWindow2" && /^(?:titlemapname|titleplaytime)$/.test(field)
            || plugin === "Vitsuno_Difficulty" && /^\d+name$/.test(field)
            || plugin === "ItemDescription" && /^(?:enchant|resist|weak|hit|eva|cri|cev|mev|mrf|cnt|hrg|mrg|trg)$/.test(field))
            return "ui";
        if (/^script|script$|filename|filepath|picture|image|audio|sound|condition|formula|eval|color|width|height|offset|keycode|variableid|fontface|fontsize|alignment|actorstatus|windowskin|internal/.test(field))
            return null;
        return /(?:texts?|messages?|label|title|descriptions?|tooltip|help|caption|header|prompt|format|テキスト|説明文|メッセージ)(?:num|\d+)?$/.test(field)
            ? "ui" : null;
    }

    function scanPluginValue(value, pluginName, key, valuePath, emit, depth) {
        depth = depth || 0;
        if (depth > 32) return;
        if (typeof value === "string") {
            var trimmed = value.trim();
            if (/^[\[{\"]/.test(trimmed)) {
                try {
                    var parsed = JSON.parse(trimmed);
                    if (parsed !== value) {
                        scanPluginValue(parsed, pluginName, key, valuePath + "/json", emit, depth + 1);
                        return;
                    }
                } catch (error) { /* ordinary string */ }
            }
            var role = pluginFieldKind(pluginName, key, valuePath);
            if (role && isText(visibleLetters(value)) && trimmed.length <= MAX_SCREEN_TEXT_LENGTH
                && !/^(?:true|false|null|undefined|#[a-f0-9]{3,8}|rgba?\(.*\))$/i.test(trimmed)
                && !/^(?:\{|\["|\[\{"|\$(?:game|data)|this\.|function\(|return |https?:\/\/|file:\/\/)/i.test(trimmed)
                && !/\.(?:png|jpe?g|webp|gif|ogg|wav|mp3|ttf|otf|js|json)$/i.test(trimmed)) {
                emit(makeEntry(role, value,
                    "rpgm:plugin:" + pluginName + ":" + valuePath, {}, null));
            }
            return;
        }
        if (Array.isArray(value)) {
            value.forEach(function (item, index) {
                scanPluginValue(item, pluginName, key, valuePath + "/" + index, emit, depth + 1);
            });
            return;
        }
        if (value && typeof value === "object") {
            Object.keys(value).forEach(function (childKey) {
                var field = /(?:HelpTexts|helpCalcTexts)$/i.test(key) && /^(?:end|timeup|prestart)$/.test(childKey)
                    ? "helpText" : childKey;
                scanPluginValue(value[childKey], pluginName, field, valuePath + "/" + childKey, emit, depth + 1);
            });
        }
    }

    function scanPluginParameters() {
        var plugins = root.$plugins;
        if (!Array.isArray(plugins)) return;
        plugins.forEach(function (plugin, index) {
            if (!plugin || plugin.status === false || plugin.name === PLUGIN_NAME || !plugin.parameters) return;
            scanPluginValue(plugin.parameters, plugin.name || String(index), "parameters", "parameters", register);
        });
    }

    function decodeJsString(value) {
        return value.replace(/\\u([0-9a-fA-F]{4})/g, function (unused, hex) {
            return String.fromCharCode(parseInt(hex, 16));
        }).replace(/\\x([0-9a-fA-F]{2})/g, function (unused, hex) {
            return String.fromCharCode(parseInt(hex, 16));
        }).replace(/\\([\\'"nrtbfv])/g, function (unused, escaped) {
            return { "\\": "\\", "'": "'", "\"": "\"", n: "\n", r: "\r", t: "\t",
                b: "\b", f: "\f", v: "\v" }[escaped];
        });
    }

    function scanPluginScripts() {
        var plugins = root.$plugins;
        if (!Array.isArray(plugins)) return;
        plugins.forEach(function (plugin) {
            if (!plugin || !plugin.status || !plugin.name || plugin.name === PLUGIN_NAME) return;
            var scriptPath = path.join(webRoot, "js", "plugins", plugin.name + ".js");
            var source;
            try { source = fs.readFileSync(scriptPath, "utf8"); }
            catch (error) { return; }

            var calls = /(?:\$gameMessage\s*\.\s*add|\.\s*(?:addCommand|drawText|drawTextEx))\s*\(\s*(["'])((?:\\.|(?!\1)[^\\\r\n])*)\1/g;
            var match;
            while ((match = calls.exec(source)) !== null) {
                var text = decodeJsString(match[2]);
                if (!isText(text) || text.length > 1000) continue;
                var isDialogue = /^\$gameMessage/.test(match[0]);
                register(makeEntry(isDialogue ? "dialogue" : "ui", text,
                    "rpgm:pluginjs:" + plugin.name + ":offset/" + match.index, {}, null));
            }

            var choiceArrays = /\.\s*setChoices\s*\(\s*\[([\s\S]{0,5000}?)\]/g;
            while ((match = choiceArrays.exec(source)) !== null) {
                var literal = /(["'])((?:\\.|(?!\1)[^\\\r\n])*)\1/g;
                var choice;
                while ((choice = literal.exec(match[1])) !== null) {
                    var choiceText = decodeJsString(choice[2]);
                    if (!isText(choiceText) || choiceText.length > 1000) continue;
                    register(makeEntry("menu", choiceText,
                        "rpgm:pluginjs:" + plugin.name + ":offset/" + (match.index + choice.index), {}, null));
                }
            }
        });
    }

    function extractPluginParameters(plugins) {
        var result = [];
        if (!Array.isArray(plugins)) return result;
        plugins.forEach(function (plugin, index) {
            if (!plugin || plugin.status === false || plugin.name === PLUGIN_NAME || !plugin.parameters) return;
            scanPluginValue(plugin.parameters, plugin.name || String(index), "parameters", "parameters",
                function (entry) {
                    result.push({
                        kind: entry.kind, text: entry.text, context: entry.context,
                        speaker_key: entry.speaker_key, speaker_display: entry.speaker_display,
                        node_id: entry.node_id, branch_path: entry.branch_path
                    });
                });
        });
        return result;
    }

    function liveScan(fileName, document) {
        // Database fields and interpreter lists are gameplay/save state. Index
        // their original values; message, choice and draw hooks own presentation.
        scanDocument(fileName, document, register, false, listRegistry);
    }

    function installDataHooks() {
        if (!root.DataManager || root.DataManager._translatorLabWrapped) return;
        root.DataManager._translatorLabWrapped = true;
        var originalLoadMap = root.DataManager.loadMapData;
        if (typeof originalLoadMap === "function") {
            root.DataManager.loadMapData = function (mapId) {
                currentMapFile = "Map" + ("000" + String(mapId)).slice(-3) + ".json";
                return originalLoadMap.apply(this, arguments);
            };
        }
        var originalOnLoad = root.DataManager.onLoad;
        root.DataManager.onLoad = function (object) {
            var result = originalOnLoad.apply(this, arguments);
            try {
                var fileName = null;
                if (object === root.$dataMap) fileName = currentMapFile;
                else if (Array.isArray(this._databaseFiles)) {
                    this._databaseFiles.some(function (definition) {
                        if (definition && root[definition.name] === object) {
                            fileName = definition.src;
                            return true;
                        }
                        return false;
                    });
                }
                if (fileName) liveScan(fileName, object);
            } catch (error) { /* retain engine behavior */ }
            return result;
        };
    }

    function interpreterContext(interpreter, commandIndex, suffix) {
        if (!interpreter || !listRegistry || !interpreter._list) return null;
        var location = listRegistry.get(interpreter._list);
        if (!location) return null;
        return "rpgm:" + location.file + ":" + location.path + "/list/" + commandIndex + suffix;
    }

    function locateChoiceIndex(interpreter, choices) {
        if (!interpreter || !Array.isArray(interpreter._list)) return -1;
        var offsets = [0, -1, 1, 2];
        for (var n = 0; n < offsets.length; n++) {
            var index = Number(interpreter._index || 0) + offsets[n];
            var command = interpreter._list[index];
            if (!command || Number(command.code) !== 102 || !command.parameters || !Array.isArray(command.parameters[0])) continue;
            if (command.parameters[0].length === choices.length && command.parameters[0].every(function (choice, i) {
                return choice === choices[i];
            })) return index;
        }
        return -1;
    }

    function queueVisible(entry, belongsToMessageScreen, alreadyReported) {
        entry = register(entry);
        if (!entry || translated(entry)) return entry;
        if (directoryMode) {
            recordRuntimeMiss(entry, entry.node_id || entry.context || "rpgmaker-runtime");
            if (!belongsToMessageScreen && !alreadyReported) capture(entry);
            return entry;
        }
        if (ready && requestEntry(entry, "live")) return entry;
        if (priority.indexOf(entry) < 0) priority.push(entry);
        return entry;
    }

    function installMessageHooks() {
        if (!root.Game_Message || root.Game_Message.prototype._translatorLabWrapped) return;
        root.Game_Message.prototype._translatorLabWrapped = true;

        if (root.Game_Interpreter) {
            [101, 102, 105].forEach(function (code) {
                var name = "command" + code;
                var original = root.Game_Interpreter.prototype[name];
                if (typeof original !== "function") return;
                root.Game_Interpreter.prototype[name] = function () {
                    var previous = activeInterpreter;
                    activeInterpreter = this;
                    messageCommandDepth++;
                    try { return original.apply(this, arguments); }
                    finally {
                        activeInterpreter = previous;
                        messageCommandDepth--;
                        if (messageCommandDepth === 0) {
                            try { flushMessageScreen(false); } catch (error) { /* retain engine behavior */ }
                        }
                    }
                };
            });
        }

        var originalAdd = root.Game_Message.prototype.add;
        root.Game_Message.prototype.add = function (text) {
            var entry = null;
            var value = null;
            var frame = null;
            try {
                var command = activeInterpreter && activeInterpreter._list
                    && activeInterpreter._list[activeInterpreter._index];
                var raw = String(text == null ? "" : text);
                var isScroll = command && Number(command.code) === 405;
                frame = isScroll ? null : messageFrame(raw, command);
                var source = canonical(frame ? frame.text : raw);
                if (isSourceText(source) && !appearsTranslated(source)) {
                    var kind = frame && frame.name ? "name" : "dialogue";
                    var suffix = isScroll ? ":scroll" : kind === "name" ? ":name" : ":dialogue";
                    var context = interpreterContext(activeInterpreter,
                        activeInterpreter ? activeInterpreter._index : -1, suffix)
                        || presentationContext(kind, source);
                    var speaker = speakerFromText(source, "");
                    entry = entriesByContext[context];
                    if (entry && (entry.text !== source || entry.kind !== kind)) entry = null;
                    if (!entry) entry = makeEntry(kind, source, context, {
                        speaker_key: speaker.key, speaker_display: speaker.display
                    }, null);
                    value = framedValue(frame, translated(entry));
                }
            } catch (error) { entry = null; value = null; }
            var args = Array.prototype.slice.call(arguments);
            args[0] = value || text;
            var result = originalAdd.apply(this, args);
            try {
                var screen = ensureMessageScreen(this);
                var slot = this._texts ? this._texts.length - 1 : -1;
                if (screen && slot >= 0) {
                    var message = this;
                    var textSlots = this._texts;
                    var setter = entry ? propertySetter(textSlots, slot, textSlots[slot], function () {
                        return root.$gameMessage === message && message._texts === textSlots;
                    }, entry.kind === "name" ? "nameBox" : "message", frame) : null;
                    if (setter) addBinding(entry, setter);
                    screen.textEntries[slot] = entry ? messageScreenEntry(entry, setter) : null;
                    if (entry) {
                        queueVisible(entry, true);
                        if (entry.kind === "name") recordUiProgressOnce(message, entry);
                    }
                    markMessageScreenDirty(screen);
                }
            } catch (error) { /* preserve the original add even if telemetry cannot be collected */ }
            return result;
        };

        var originalClear = root.Game_Message.prototype.clear;
        if (typeof originalClear === "function") {
            root.Game_Message.prototype.clear = function () {
                var result = originalClear.apply(this, arguments);
                if (root.$gameMessage === this) {
                    try {
                        if (messageScreen && messageScreen.timer) clearTimeout(messageScreen.timer);
                        messageScreen = null;
                        uiProgressRegistry = typeof WeakMap !== "undefined" ? new WeakMap() : null;
                        uiProgressFallback = { keys: Object.create(null), count: 0 };
                        ensureMessageScreen(this);
                        // Clearing is an authoritative empty page, including
                        // when an older direct-add flush was still queued.
                        flushMessageScreen(false);
                    } catch (error) { /* clearing the real message must always succeed */ }
                }
                return result;
            };
        }

        function flushBeforeRead(prototype, name) {
            var original = prototype && prototype[name];
            if (typeof original !== "function") return;
            prototype[name] = function () {
                try { flushMessageScreen(false); } catch (error) { /* presentation remains native */ }
                return original.apply(this, arguments);
            };
        }
        flushBeforeRead(root.Game_Message.prototype, "allText");
        flushBeforeRead(root.Window_Message && root.Window_Message.prototype, "startMessage");
        flushBeforeRead(root.Window_ScrollText && root.Window_ScrollText.prototype, "startMessage");

        var originalChoices = root.Game_Message.prototype.setChoices;
        root.Game_Message.prototype.setChoices = function (choices, defaultType, cancelType) {
            var message = this;
            var generation = (message._enCnChoiceGeneration || 0) + 1;
            message._enCnChoiceGeneration = generation;
            var selectedEntries = [];
            var translatedChoices = choices;
            try {
                var commandIndex = locateChoiceIndex(activeInterpreter, choices);
                translatedChoices = choices.map(function (choice, choiceIndex) {
                    if (!isSourceText(choice) || appearsTranslated(choice)) return choice;
                    var context = commandIndex >= 0 && interpreterContext(activeInterpreter, commandIndex,
                        ":choice/" + choiceIndex) || presentationContext("menu", choice);
                    var source = canonical(choice);
                    var entry = entriesByContext[context];
                    if (entry && entry.text !== source) entry = null;
                    if (!entry) entry = makeEntry("menu", choice, context, {
                        branch_path: "choice:" + choiceIndex
                    }, null);
                    selectedEntries[choiceIndex] = entry;
                    return translated(entry) || choice;
                });
            } catch (error) { translatedChoices = choices; selectedEntries = []; }
            var args = Array.prototype.slice.call(arguments);
            args[0] = translatedChoices;
            var result = originalChoices.apply(this, args);
            try {
                var screen = ensureMessageScreen(this);
                var choiceSlots = this._choices;
                var presentationBindings = [];
                if (screen) screen.choiceEntries = [];
                selectedEntries.forEach(function (entry, choiceIndex) {
                    if (!entry) return;
                    var setter = propertySetter(choiceSlots, choiceIndex, choiceSlots[choiceIndex], function () {
                        return root.$gameMessage === message && message._choices === choiceSlots
                            && message._enCnChoiceGeneration === generation;
                    }, "choice");
                    addBinding(entry, setter);
                    presentationBindings[choiceIndex] = setter;
                    if (screen) screen.choiceEntries[choiceIndex] = messageScreenEntry(entry, setter);
                    queueVisible(entry, true);
                });
                if (choicePresentationBindings && choiceSlots)
                    choicePresentationBindings.set(choiceSlots, presentationBindings);
                markMessageScreenDirty(screen);
            } catch (error) { /* preserve choices, callbacks and the original return value */ }
            return result;
        };
    }

    function installChoicePresentationAdapter() {
        var pictures = root.Galv && root.Galv.CPICS;
        if (!choicePresentationBindings || !pictures || typeof pictures.setPic !== "function"
            || pictures.setPic._translatorLabWrapped) return;
        var originalSetPic = pictures.setPic;
        pictures.setPic = function (index, match) {
            var message = root.$gameMessage;
            var slots = message && message._choices;
            var bindings = slots && choicePresentationBindings.get(slots);
            var setter = bindings && bindings[index];
            var before = slots && slots[index];
            var tag = match && match[0];
            // Authorize only the exact metadata removal performed by Galv's
            // public adapter, while this message generation is still active.
            var expected = typeof before === "string" && typeof tag === "string"
                && /^<p:[^<>\r\n]*>$/i.test(tag) && before.indexOf(tag) >= 0
                && setter && bindingIsCurrent(setter) ? before.replace(tag, "") : null;
            var result = originalSetPic.apply(this, arguments);
            if (expected !== null && root.$gameMessage === message && message._choices === slots
                && slots[index] === expected && (!setter._translatorLabBindingActive || setter._translatorLabBindingActive())) {
                setter._enCnLastApplied = expected;
                setter._enCnConsumedChoiceTag = tag;
            }
            return result;
        };
        pictures.setPic._translatorLabWrapped = true;
    }

    function installFontFallbacks() {
        var family = canonical(process.env.EN_CN_LT_FONT_FAMILY);
        var families = [];
        try {
            var configured = JSON.parse(process.env.EN_CN_LT_FONT_FAMILIES || "[]");
            if (Array.isArray(configured)) families = configured;
        } catch (error) { /* Keep the single-family compatibility setting. */ }
        if (!families.length && family) families = [family];
        var seen = Object.create(null);
        families = families.slice(0, 16).map(canonical).filter(function (name) {
            var key = name.toLowerCase();
            if (!name || name.length > 128 || /[\x00-\x1f]/.test(name) || seen[key]) return false;
            seen[key] = true;
            return true;
        });
        if (!families.length) return;
        function withFallback(value) {
            var original = typeof value === "string" ? value : "";
            var remaining = original.split(",").filter(function (part) {
                var key = part.trim().replace(/^["']|["']$/g, "").toLowerCase();
                return key && !seen[key];
            });
            var preferred = families.map(function (name) {
                return '"' + name.replace(/\\/g, "\\\\").replace(/"/g, '\\"') + '"';
            });
            // The ordered system fonts lead; the game font remains available
            // for its private-use icon glyphs and other unsupported characters.
            return preferred.concat(remaining).join(", ");
        }
        function wrap(prototype, name) {
            if (!prototype || !Object.prototype.hasOwnProperty.call(prototype, name)
                || typeof prototype[name] !== "function" || prototype[name]._enCnFontFallback) return;
            var original = prototype[name];
            prototype[name] = function () { return withFallback(original.apply(this, arguments)); };
            prototype[name]._enCnFontFallback = true;
        }
        Object.keys(root).filter(function (key) { return /^Window_/.test(key); }).forEach(function (key) {
            var windowClass = root[key];
            var prototype = typeof windowClass === "function" && windowClass.prototype;
            if (prototype && (windowClass === root.Window_Base
                || root.Window_Base.prototype.isPrototypeOf(prototype))) wrap(prototype, "standardFontFace");
        });
        // MZ obtains its default face from Game_System instead of Window_Base.
        if (root.Game_System) wrap(root.Game_System.prototype, "mainFontFace");
    }

    function dynamicDisplaySource(text) {
        return /(?:\\|\x1b)(?:(?:V|N|P|AC|AN|PC|PN|NC|NI|NW|NA|NE|NS|NT|II|IW|IA|IS|IT|ITEM|WEAPON|ARMOR|SKILL|STATE)\[|G(?:[^A-Za-z]|$))/i.test(String(text || ""));
    }

    function resolvedControlSource(text) {
        return String(text || "").replace(/\\/g, "\\\\").replace(/\x1b/g, "\\");
    }

    function renderResolvedControlSource(text) {
        return String(text || "").replace(/\\/g, "\x1b").replace(/\x1b\x1b/g, "\\");
    }

    function presentationContext(kind, text) {
        var source = canonical(text);
        if (source.length <= 450 && !/[\x00-\x1f\x7f-\x9f]/.test(source))
            return "rpgm:runtime:" + kind + ":" + source;
        return "rpgm:runtime:" + kind + ":display:" + require("crypto").createHash("sha256").update(source, "utf8").digest("hex");
    }

    function visualBinding(target, key, isCurrent, redraw) {
        var setter = function () { return setter._translatorLabBindingIsCurrent(); };
        setter._translatorLabBindingTarget = target;
        setter._translatorLabBindingKey = key;
        setter._translatorLabBindingKind = "presentation";
        setter._translatorLabBindingIsCurrent = isCurrent;
        setter._enCnRedraw = redraw;
        return setter;
    }

    function bitmapFontState(bitmap) {
        var state = {};
        ["fontFace", "fontSize", "fontBold", "fontItalic", "textColor", "outlineColor", "outlineWidth", "paintOpacity"]
            .forEach(function (key) { state[key] = bitmap[key]; });
        return state;
    }

    function restoreBitmapFont(bitmap, state) {
        Object.keys(state).forEach(function (key) { bitmap[key] = state[key]; });
    }

    function renderedMessageOwnerIsCurrent(window, record) {
        if (!record || !renderedMessageStates || renderedMessageStates.get(window) !== record
            || record.screen !== messageScreen || root.$gameMessage !== record.screen.message
            || root.$gameMessage._texts !== record.screen.texts || window.contents !== record.bitmap
            || root.SceneManager && root.SceneManager._scene !== record.scene) return false;
        // Native MV discards its cursor after printing, while the same page
        // stays visible for pause or choice input. Only a confirmed native
        // completion owns that null cursor; an arbitrary clear never does.
        if (window._textState !== record.state && !(record.waiting && window._textState === null
            && (!visualSurfaces || visualSurfaces.get(record.bitmap) === record.waitingSurface))) return false;
        return record.slotValues.length === record.screen.texts.length
            && record.slotValues.every(function (text, index) {
                if (record.screen.texts[index] === text) return true;
                var binding = record.slotBindings[index];
                return binding && record.screen.textEntries[index] === binding && bindingIsCurrent(binding.setter)
                    && canonical(record.screen.texts[index]) === canonical(binding.setter._enCnLastApplied);
            });
    }

    function paintResolvedMessage(window, record) {
        // A private visual cursor never runs Window_Message's CE, waits,
        // pauses, input or completion handlers. The native text/index stays
        // authoritative and continues to execute its controls exactly once.
        var base = root.Window_Base && root.Window_Base.prototype;
        var bitmap = window && window.contents;
        if (!renderedMessageOwnerIsCurrent(window, record) || !base || !bitmap || typeof bitmap.clear !== "function"
            || typeof base.processCharacter !== "function") return false;
        var source = record.lineMode && record.paintLines ? (record.screen.texts || []).join("\n")
            .replace(/<WordWrap>/gi, "").replace(/<br>/gi, "\n") : translated(record.entry);
        var value = renderResolvedControlSource(source);
        if (!value) return false;
        var surface = visualSurfaces && visualSurfaces.get(bitmap);
        if (record.paintedValue === value && record.paintedIndex === record.state.index
            && record.paintedSurface === surface) return true;
        var painter = Object.create(base);
        // Native MV/MZ accessors require initialized window sprites. This
        // visual-only cursor owns its drawing data and never constructs or
        // borrows those sprites; the real window supplies its color palette.
        Object.defineProperties(painter, {
            contents: { value: bitmap, writable: true, configurable: true },
            windowskin: { value: window.windowskin, configurable: true }
        });
        painter._wordWrap = window._wordWrap;
        painter.standardFontFace = function () { return record.font.fontFace; };
        painter.standardFontSize = function () { return record.font.fontSize; };
        painter.processNewLine = base.processNewLine;
        painter.processEscapeCharacter = function (code, textState) {
            code = String(code || "").toUpperCase();
            var match = /^\[([^\]\r\n]*)\]|^<([^>\r\n]*)>/.exec(textState.text.slice(textState.index));
            var argument = match ? match[1] === undefined ? match[2] : match[1] : "";
            if (match) textState.index += match[0].length;
            if (code === "C" && typeof this.textColor === "function") bitmap.textColor = this.textColor(Number(argument));
            else if (code === "C" && root.ColorManager && typeof root.ColorManager.textColor === "function")
                bitmap.textColor = root.ColorManager.textColor(Number(argument));
            else if (code === "FS" && Number(argument) > 0) bitmap.fontSize = Number(argument);
            else if (code === "{" || code === "}") bitmap.fontSize = Math.max(12, Math.min(108, bitmap.fontSize + (code === "{" ? 6 : -6)));
            else if (code === "FN" && argument) bitmap.fontFace = argument;
            else if (code === "OW" && Number(argument) >= 0) bitmap.outlineWidth = Number(argument);
            else if (code === "OC" && typeof this.textColor === "function") bitmap.outlineColor = this.textColor(Number(argument));
            else if ((code === "I" || code === "E") && typeof this.processDrawIcon === "function") this.processDrawIcon(Number(argument), textState);
        };
        var font = bitmapFontState(bitmap);
        try {
            restoreBitmapFont(bitmap, record.font);
            // MZ buffers glyph runs and takes a TextState in newLineX. Build
            // a visual-only state without calling createTextState, which would
            // expand variables and run the message hooks a second time.
            var buffered = typeof base.flushTextState === "function" && typeof base.createTextBuffer === "function";
            var textState = { text: value, index: 0, x: 0, y: 0, left: 0, height: record.font.fontSize + 8 };
            if (buffered) {
                textState.width = record.state.width || bitmap.width;
                textState.rtl = root.Utils && typeof root.Utils.containsArabic === "function"
                    ? root.Utils.containsArabic(value) : !!record.state.rtl;
                textState.buffer = painter.createTextBuffer(textState.rtl);
                textState.drawing = true;
                textState.startY = textState.outputWidth = textState.outputHeight = 0;
            }
            var left = typeof window.newLineX !== "function" ? 0 : buffered ? window.newLineX(textState) : window.newLineX();
            textState.x = textState.startX = textState.left = left;
            if (typeof painter.calcTextHeight === "function") textState.height = painter.calcTextHeight(textState, false);
            bitmap.clear();
            var faceVisible = window._faceBitmap || root.$gameMessage
                && typeof root.$gameMessage.faceName === "function" && root.$gameMessage.faceName();
            if (typeof window.drawMessageFace === "function" && faceVisible) window.drawMessageFace();
            var limit = value.length * 2 + 1;
            while (textState.index < value.length && limit-- > 0) base.processCharacter.call(painter, textState);
            if (buffered) painter.flushTextState(textState);
            record.paintedValue = value;
            record.paintedIndex = record.state.index;
            record.paintedSurface = visualSurfaces && visualSurfaces.get(bitmap);
            if (record.waiting) record.waitingSurface = record.paintedSurface;
            return textState.index >= value.length;
        } finally { restoreBitmapFont(bitmap, font); }
    }

    function installResolvedMessageHooks() {
        var prototype = root.Window_Message && root.Window_Message.prototype;
        if (!prototype || !renderedMessageStates || prototype._enCnResolvedMessageWrapped) return;
        var originalStart = prototype.startMessage;
        var originalConvert = prototype.convertEscapeCharacters;
        if (typeof originalStart !== "function" || typeof originalConvert !== "function") return;
        prototype._enCnResolvedMessageWrapped = true;
        prototype.convertEscapeCharacters = function (text) {
            var value = originalConvert.apply(this, arguments);
            var frame = presentationFrames[presentationFrames.length - 1];
            if (frame && frame.kind === "message" && frame.target === this) {
                frame.source = value;
                frame.dynamic = dynamicDisplaySource(text);
            }
            return value;
        };
        prototype.startMessage = function () {
            renderedMessageStates.delete(this);
            var frame = { kind: "message", target: this, source: null };
            presentationFrames.push(frame);
            var result;
            try { result = originalStart.apply(this, arguments); }
            finally { presentationFrames.pop(); }
            var screen = ensureMessageScreen(root.$gameMessage);
            if (!screen || !this._textState) return result;
            var window = this;
            var state = this._textState;
            var bitmap = this.contents;
            var scene = root.SceneManager && root.SceneManager._scene;
            var slotValues = Array.prototype.slice.call(screen.texts || []);
            var slotBindings = screen.textEntries.slice();
            var source = resolvedControlSource(frame.source);
            var entry = frame.dynamic && isSourceText(frame.source) && !appearsTranslated(frame.source)
                ? makeEntry("dialogue", source, presentationContext("dialogue", source), {}, null) : null;
            if (entry) {
                // Cache the complete expanded display under its own identity,
                // while retaining the first live source slot as the route
                // anchor. A player name expansion must not discard Map/list
                // provenance or write the page translation into that line.
                screen.textEntries.some(function (binding) {
                    if (!binding || !bindingIsCurrent(binding.setter)) return false;
                    var location = binding.entry.node_id || binding.entry.context;
                    if (!/^rpgm:(?!runtime:)[^:]+:/.test(location)) return false;
                    entry.node_id = location;
                    entry.speaker_key = binding.entry.speaker_key;
                    entry.speaker_display = binding.entry.speaker_display;
                    entry.branch_path = binding.entry.branch_path;
                    return true;
                });
            }
            var record = { screen: screen, state: state, entry: entry, bitmap: bitmap, scene: scene,
                slotValues: slotValues, slotBindings: slotBindings,
                font: bitmap ? bitmapFontState(bitmap) : {} };
            renderedMessageStates.set(window, record);
            if (!entry) {
                record.lineMode = true;
                record.paintLines = false;
                delete screen.renderedBinding;
                return result;
            }
            var setter = visualBinding(window, "resolved-message", function () {
                return renderedMessageOwnerIsCurrent(window, record);
            }, function () { paintResolvedMessage(window, record); });
            addBinding(entry, setter);
            entry = queueVisible(entry, true);
            if (!entry) return result;
            record.entry = entry;
            screen.renderedBinding = messageScreenEntry(entry, setter);
            screen.dirty = true;
            flushMessageScreen(false);
            if (translated(entry)) paintResolvedMessage(window, record);
            return result;
        };
        var originalEnd = prototype.onEndOfText;
        if (typeof originalEnd === "function") prototype.onEndOfText = function () {
            var record = renderedMessageStates.get(this);
            var completing = record && this._textState === record.state
                && renderedMessageOwnerIsCurrent(this, record);
            var result = originalEnd.apply(this, arguments);
            if (completing && this._textState === null && renderedMessageStates.get(this) === record
                && record.screen === messageScreen && root.$gameMessage === record.screen.message
                && root.$gameMessage._texts === record.screen.texts && this.contents === record.bitmap
                && (!root.SceneManager || root.SceneManager._scene === record.scene)) {
                record.waiting = true;
                record.waitingSurface = visualSurfaces && visualSurfaces.get(record.bitmap);
            }
            return result;
        };
        var originalUpdate = prototype.updateMessage;
        if (typeof originalUpdate === "function") prototype.updateMessage = function () {
            var result = originalUpdate.apply(this, arguments);
            var record = renderedMessageStates.get(this);
            if (renderedMessageOwnerIsCurrent(this, record)
                && (record.lineMode && record.paintLines
                    || record.screen.renderedBinding && bindingIsCurrent(record.screen.renderedBinding.setter)))
                paintResolvedMessage(this, record);
            return result;
        };
    }

    function isWindowType(target, type) {
        return typeof root[type] === "function" && target instanceof root[type];
    }

    function runtimeUiEntry(text, target, maximum, observe, role) {
        if (!isSourceText(text) || canonical(text).length > (maximum || 1000) || appearsTranslated(text)) return null;
        var plain = visibleLetters(text);
        if (/^(?:https?:\/\/|file:\/\/|www\.|[A-Za-z]:[\\/])/.test(plain)
            || /^@[A-Za-z0-9_.-]{1,64}$/.test(plain)
            || /^[0-9a-f]{32,}$/i.test(plain)
            || /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(plain)
            || (!/\s/.test(plain) && (/\.(?:png|jpe?g|webp|gif|mp[34]|ogg|wav|ttf|otf|js|json)$/i.test(plain)
                || /^[A-Za-z0-9]+(?:_[A-Za-z0-9]+)+$/.test(plain)
                || /^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){2,}$/.test(plain)))) return null;
        var existing = role ? entriesByText[textKey(role, text)]
            : entriesByText[textKey("ui", text)]
                || entriesByText[textKey("name", text)]
                || entriesByText[textKey("description", text)];
        // The database occurrence is useful for classifying this visible word,
        // but does not prove that its contextual translation belongs here.
        var entry = makeEntry(role || (existing ? existing.kind : "ui"), text,
            presentationContext("ui", text), {}, null);
        if (observe === false) return entry;
        // The direct socket mode can promote the database work it just
        // submitted. Directory mode always retains the actual display key.
        if (!directoryMode && existing && inflightByKey[entryKey(existing)]) entry = existing;
        entry = register(entry);
        if (!entry) return null;
        recordUiProgressOnce(target, entry);
        return queueVisible(entry, false, true);
    }

    function windowPresentation(text, window, observe, role) {
        if (typeof text !== "string") return null;
        var frame = null;
        if (!role) {
            if (isWindowType(window, "Window_ChoiceList")) {
                // Native command lists redraw the same choices through the
                // generic command and text APIs. The message owns those slots.
                if (root.$gameMessage && Array.isArray(root.$gameMessage._choices)
                    && root.$gameMessage._choices.indexOf(text) >= 0) return null;
                role = "menu";
            } else if (isWindowType(window, "Window_NameBox")) role = "name";
            else if (isWindowType(window, "Window_Help")) role = "description";
            else if (isWindowType(window, "Window_Command")) role = "ui";
        }
        if (role === "name") {
            frame = nameLabel(text);
            if (!frame) return null;
        } else if (role !== "menu") {
            // GetInformation adds its own font size at draw time. Respect
            // explicit full-string UI entries, otherwise look up the body.
            var font = /^((?:\\|\x1b)FS\[\d+\])([\s\S]+)$/i.exec(text);
            if (font && !entriesByText[textKey("ui", text)]
                && !translated({ kind: "ui", text: text, context: presentationContext("ui", text) })) {
                frame = { prefix: font[1], text: font[2], suffix: "" };
                role = role || "ui";
            }
        }
        var entry = runtimeUiEntry(frame ? frame.text : text, window, MAX_SCREEN_TEXT_LENGTH, observe, role);
        if (!entry) return null;
        return { entry: entry, value: framedValue(frame, translated(entry)) };
    }

    function installVisualSurfaceHooks() {
        var prototype = root.Bitmap && root.Bitmap.prototype;
        if (!prototype || !visualSurfaces || prototype._enCnVisualSurfaceWrapped) return;
        prototype._enCnVisualSurfaceWrapped = true;
        var originalClear = prototype.clear;
        if (typeof originalClear === "function") prototype.clear = function () {
            var result = originalClear.apply(this, arguments);
            var previous = visualSurfaces.get(this);
            visualSurfaces.set(this, { generation: previous ? previous.generation + 1 : 1,
                draws: [], untracked: false });
            return result;
        };
        ["drawText", "blt", "bltImage", "fillRect", "fillAll", "gradientFillRect", "drawCircle", "strokeRect", "clearRect"]
            .forEach(function (name) {
                var original = prototype[name];
                if (typeof original !== "function") return;
                prototype[name] = function () {
                    var surface = visualSurfaces.get(this);
                    var frame = presentationFrames[presentationFrames.length - 1];
                    if (surface && (!frame || frame.kind !== "ui" || frame.target.contents !== this))
                        surface.untracked = true;
                    return original.apply(this, arguments);
                };
            });
    }

    function uiDrawIsMeasurement(window, args) {
        var bitmap = window && window.contents;
        var y = Number(args[2]);
        return !!window._checkWordWrapMode || !!bitmap && isFinite(y)
            && typeof bitmap.height === "number" && y >= bitmap.height;
    }

    function uiDrawIsRepaintSafe(text) {
        var codes = /(?:\\|\x1b)([A-Za-z]+|[{}.!|^><$])/g, match;
        while ((match = codes.exec(String(text || "")))) {
            if (!/^(?:C|I|V|N|P|G|FS|FN|OC|OW|PX|PY|MSGCORE|FR|FB|FI|\{|\})$/i.test(match[1])) return false;
        }
        return !/<(?:eval|script)\b/i.test(String(text || ""));
    }

    function bindWindowDraw(frame) {
        var window = frame.target;
        var bitmap = window.contents;
        var surface = visualSurfaces && bitmap && visualSurfaces.get(bitmap);
        if (!surface) return;
        if (frame.measuring) return;
        var args = frame.args.slice();
        // Repaint the exact expansion observed by the original synchronous
        // draw. A late cache result must not reread a changed game variable.
        if (frame.resolved && frame.nativeSource !== undefined) args[0] = frame.nativeSource;
        if (!uiDrawIsRepaintSafe(args[0])) { surface.untracked = true; return; }
        var drawing = { window: window, name: frame.name, args: args, font: frame.font, role: frame.role,
            scene: root.SceneManager && root.SceneManager._scene, source: frame.entry && frame.entry.text };
        // An explicit redraw at the same native text origin supersedes its
        // earlier observation. Late results may not resurrect that old label.
        surface.draws = surface.draws.filter(function (previous) {
            return previous.window !== window
                || previous.args[1] !== drawing.args[1] || previous.args[2] !== drawing.args[2];
        });
        if (surface.draws.length >= MAX_SCREEN_ENTRIES) { surface.untracked = true; return; }
        surface.draws.push(drawing);
        if (!frame.entry) return;
        var setter = visualBinding(bitmap, frame.name + ":" + surface.draws.length, function () {
            return visualSurfaces.get(bitmap) === surface && window.contents === bitmap
                && (!root.SceneManager || root.SceneManager._scene === drawing.scene)
                && surface.draws.indexOf(drawing) >= 0 && !surface.untracked
                && window.visible !== false && window.openness !== 0;
        }, function () {
            if (repaintingSurface) return;
            // Only an observed clear followed entirely by tracked text draws
            // owns this canvas. Never erase unrelated icons, gauges or native
            // typewriter output, and never rerun a gameplay calculation.
            var draws = surface.draws.slice();
            var font = bitmapFontState(bitmap);
            repaintingSurface = true;
            try {
                bitmap.clear();
                draws.forEach(function (draw) {
                    restoreBitmapFont(bitmap, draw.font);
                    if (draw.role) presentationFrames.push({ kind: "role", target: draw.window, role: draw.role });
                    try { draw.window[draw.name].apply(draw.window, draw.args); }
                    finally { if (draw.role) presentationFrames.pop(); }
                });
            } finally { restoreBitmapFont(bitmap, font); repaintingSurface = false; }
        });
        addBinding(frame.entry, setter);
    }

    function translatedQuestText(kind, text, context) {
        if (typeof text !== "string" || (text.charAt(0) === "<" && text.charAt(text.length - 1) === ">")
            || !isSourceText(text) || appearsTranslated(text)) return text;
        var entry = makeEntry(kind, text, context, {}, null);
        var value = translated(entry);
        if (!value) queueVisible(entry, false, false);
        return value || text;
    }

    function installGameusQuestSystemAdapter() {
        var prototype = root.Window_QuestInfo && root.Window_QuestInfo.prototype;
        if (!prototype || prototype._enCnQuestDataWrapped) return;
        prototype._enCnQuestDataWrapped = true;

        // GameusQuestSystem paints into a private Bitmap with drawText instead
        // of Window_Base.contents, so the standard window drawing hooks cannot
        // observe these values. Pass a presentation-only object to the plugin;
        // never rewrite $gameQuests or its save-backed step/status arrays.
        [
            ["drawQuestInfo", function (quest) {
                if (!quest || typeof quest !== "object") return quest;
                var view = Object.create(quest);
                view.name = translatedQuestText("ui", quest.name, "Quests:name");
                view.desc = translatedQuestText("description", quest.desc, "Quests:desc");
                return view;
            }],
            ["drawQuestSteps", function (quest) {
                if (!quest || typeof quest !== "object" || !Array.isArray(quest.steps)) return quest;
                var view = Object.create(quest);
                view.steps = quest.steps.map(function (step) {
                    if (!Array.isArray(step)) return step;
                    var copy = step.slice();
                    if (copy[6] && typeof copy[0] === "string")
                        copy[0] = translatedQuestText("description", copy[0], "Quests:steps");
                    return copy;
                });
                return view;
            }]
        ].forEach(function (item) {
            var name = item[0], prepare = item[1], original = prototype[name];
            if (typeof original !== "function" || original._enCnQuestDataWrapped) return;
            var wrapped = function (quest) {
                return original.call(this, prepare(quest));
            };
            wrapped._enCnQuestDataWrapped = true;
            prototype[name] = wrapped;
        });
    }

    function installDynamicPictureAdapter() {
        var prototype = root.Sprite_Picture && root.Sprite_Picture.prototype;
        if (!prototype || typeof prototype.makeDynamicBitmap !== "function"
            || typeof prototype._processText !== "function" || typeof prototype._processCharacter !== "function"
            || prototype._enCnDynamicTextWrapped) return;
        prototype._enCnDynamicTextWrapped = true;
        var original = prototype.makeDynamicBitmap;
        prototype.makeDynamicBitmap = function () {
            var info = this.dTextInfo;
            if (!info || typeof info.value !== "string") return original.apply(this, arguments);
            var sprite = this;
            var picture = typeof sprite.picture === "function" ? sprite.picture() : null;
            var scene = root.SceneManager && root.SceneManager._scene;
            var source = info.value;
            var display = resolvedControlSource(source);
            var entries = [], changed = false;
            // DTextPicture appends a newline per command. When the original
            // command boundaries still match, use the separately indexed
            // labels. Retain a complete cached picture if one already exists.
            var whole = runtimeUiEntry(display, this, MAX_SCREEN_TEXT_LENGTH, false, "ui");
            if (!whole) return original.apply(this, arguments);
            var lines = display.split("\n");
            if (!/\n$/.test(display) || lines.length < 3 || lines.length > MAX_SCREEN_ENTRIES + 1
                || typeof info.originalValue !== "string" || info.originalValue.split("\n").length !== lines.length
                || translated(whole)) lines = [display];
            var value = lines.map(function (line) {
                var entry = runtimeUiEntry(line, sprite, MAX_SCREEN_TEXT_LENGTH, true, "ui");
                if (!entry) return line;
                entries.push(entry);
                var label = translated(entry);
                if (!label) return line;
                changed = true;
                return /^\s*/.exec(line)[0] + label + /\s*$/.exec(line)[0];
            }).join("\n");
            if (entries.length && picture) {
                var name = picture._name;
                var setter = visualBinding(sprite, "dynamic-picture", function () {
                    var current = typeof sprite.picture === "function" ? sprite.picture() : null;
                    return current === picture && current.dTextInfo === info && info.value === source
                        && current._name === name && (!root.SceneManager || root.SceneManager._scene === scene)
                        && sprite.visible !== false;
                }, function () { sprite.makeDynamicBitmap(); });
                entries.forEach(function (entry) { addBinding(entry, setter); });
            }
            if (!changed) return original.apply(this, arguments);
            // Game_Picture.dTextInfo is serialized game state. A sprite-local
            // copy serves both native measuring and drawing passes, then is
            // discarded even if a plugin draw throws.
            var presentationInfo = Object.create(info);
            presentationInfo.value = renderResolvedControlSource(value);
            this.dTextInfo = presentationInfo;
            try { return original.apply(this, arguments); }
            finally { this.dTextInfo = info; }
        };
    }

    function installUiHooks() {
        if (!root.Window_Base || root.Window_Base.prototype._translatorLabUiWrapped) return;
        root.Window_Base.prototype._translatorLabUiWrapped = true;
        var originalConvert = root.Window_Base.prototype.convertEscapeCharacters;
        if (typeof originalConvert === "function") root.Window_Base.prototype.convertEscapeCharacters = function (text) {
            var value = originalConvert.apply(this, arguments);
            var frame = presentationFrames[presentationFrames.length - 1];
            if (frame && frame.kind === "ui" && frame.target === this && frame.nativeSource === undefined)
                frame.nativeSource = resolvedControlSource(value);
            if (frame && frame.kind === "ui" && frame.target === this && !frame.resolved
                && dynamicDisplaySource(frame.args[0])) {
                frame.resolved = true;
                var display = windowPresentation(frame.nativeSource, this, !frame.measuring, frame.role);
                frame.entry = display && display.entry;
                var translatedValue = display && display.value;
                return translatedValue ? renderResolvedControlSource(translatedValue) : value;
            }
            return value;
        };
        function wrapDraw(prototype, name) {
            var original = prototype[name];
            if (!Object.prototype.hasOwnProperty.call(prototype, name)
                || typeof original !== "function" || original._enCnWindowDrawWrapped) return;
            prototype[name] = function (text) {
                var parent = presentationFrames[presentationFrames.length - 1];
                if (parent && parent.kind === "ui" && parent.target === this)
                    return original.apply(this, arguments);
                var args = Array.prototype.slice.call(arguments);
                var measuring = uiDrawIsMeasurement(this, args);
                var role = parent && parent.kind === "role" && parent.target === this ? parent.role : null;
                var dynamic = name !== "drawText" && dynamicDisplaySource(text);
                var useExpansion = dynamic && this.convertEscapeCharacters === root.Window_Base.prototype.convertEscapeCharacters;
                var display = useExpansion ? null : windowPresentation(text, this, !measuring, role);
                var frame = { kind: "ui", target: this, name: name, args: Array.prototype.slice.call(arguments),
                    entry: display && display.entry, role: role, resolved: !!(dynamic && display && display.value), measuring: measuring,
                    font: this.contents ? bitmapFontState(this.contents) : {} };
                if (display && display.value) arguments[0] = display.value;
                presentationFrames.push(frame);
                var result;
                try { result = original.apply(this, arguments); }
                finally { presentationFrames.pop(); }
                bindWindowDraw(frame);
                return result;
            };
            prototype[name]._enCnWindowDrawWrapped = true;
        }
        function wrapRole(prototype, name, role) {
            if (!Object.prototype.hasOwnProperty.call(prototype, name) || typeof prototype[name] !== "function") return;
            var original = prototype[name];
            prototype[name] = function () {
                presentationFrames.push({ kind: "role", target: this, role: role });
                try { return original.apply(this, arguments); }
                finally { presentationFrames.pop(); }
            };
        }
        Object.keys(root).filter(function (key) { return /^Window_/.test(key); }).forEach(function (key) {
            var windowClass = root[key];
            var prototype = typeof windowClass === "function" && windowClass.prototype;
            if (!prototype || !(windowClass === root.Window_Base || root.Window_Base.prototype.isPrototypeOf(prototype))) return;
            // drawQuestTextEx is the public complete-string drawing API used
            // by QuestJournal. It is bounded like ordinary Window_Base text;
            // no character-level or arbitrary Bitmap discovery is installed.
            ["drawText", "drawTextEx", "drawQuestTextEx"].forEach(function (name) { wrapDraw(prototype, name); });
            if (windowClass === root.Window_Base || windowClass === root.Window_StatusBase) {
                wrapRole(prototype, "drawActorName", "name");
                wrapRole(prototype, "drawActorNickname", "name");
                wrapRole(prototype, "drawItemName", "ui");
            }
        });
        installGameusQuestSystemAdapter();
        var originalCreateContents = root.Window_Base.prototype.createContents;
        if (typeof originalCreateContents === "function") root.Window_Base.prototype.createContents = function () {
            var previous = this.contents;
            var result = originalCreateContents.apply(this, arguments);
            if (visualSurfaces && root.Bitmap && this.contents instanceof root.Bitmap && this.contents !== previous)
                visualSurfaces.set(this.contents, { generation: 1, draws: [], untracked: false });
            return result;
        };
        if (root.Window_Command && typeof root.Window_Command.prototype.addCommand === "function") {
            var originalAddCommand = root.Window_Command.prototype.addCommand;
            root.Window_Command.prototype.addCommand = function (name) {
                if (isWindowType(this, "Window_ChoiceList")) return originalAddCommand.apply(this, arguments);
                var isMenu = ["Window_TitleCommand", "Window_MenuCommand", "Window_GameEnd", "Window_Options"].some(function (type) {
                    return typeof root[type] === "function" && this.constructor === root[type];
                }, this);
                var fixed = isMenu && typeof name === "string" && sharedUiTranslations[canonical(name).toLowerCase()];
                if (fixed) {
                    arguments[0] = fixed;
                    return originalAddCommand.apply(this, arguments);
                }
                var entry = runtimeUiEntry(name, this, MAX_SCREEN_TEXT_LENGTH, true, "ui");
                if (entry) arguments[0] = translated(entry) || name;
                return originalAddCommand.apply(this, arguments);
            };
        }
        installFontFallbacks();
    }

    try {
        loadCache();
        loadRuntimeMissKeys();
        if (directoryMode) {
            cachePollTimer = setInterval(reloadCacheIfChanged, CACHE_POLL_MS);
            if (cachePollTimer && typeof cachePollTimer.unref === "function") cachePollTimer.unref();
        }
        if (!directoryMode) {
            scanFiles();
            scanPluginParameters();
            scanPluginScripts();
        }
        installDataHooks();
        installMessageHooks();
        installChoicePresentationAdapter();
        installUiHooks();
        installVisualSurfaceHooks();
        installResolvedMessageHooks();
        installDynamicPictureAdapter();
        connect();
    } catch (error) {
        if (cachePollTimer) clearInterval(cachePollTimer);
        startupFailure("initialization_failed", error);
    }
})(typeof globalThis !== "undefined" ? globalThis : this);
