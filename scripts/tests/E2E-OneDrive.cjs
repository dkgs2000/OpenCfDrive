// The server of -Backend onedrive: microsoft-onedrive-mock
// (https://github.com/pubkey/microsoft-onedrive-mock), which answers as
// OneDrive's own API does and keeps everything in memory. A server like it
// finds files and folders by their IDs, not by their paths, and rclone
// remembers the IDs of folders for it.
//
//   node E2E-OneDrive.cjs <folder E2E-Setup-OneDrive.ps1 made> <port>
//
// The mock is used as it is published. Four things rclone needs are added here:
//
//   - rclone names the drive (/drives/<id>/...), the mock knows only the
//     user's own (/me/drive/...). There is one drive, so they are the same.
//   - Before it renames a folder, rclone asks for it with an empty path
//     (items/<id>:/), which is the folder itself. The mock refuses that.
//   - The mock stamps its own time on every change. OneDrive keeps the time a
//     client gives a file (fileSystemInfo), also when it is renamed or moved.
//   - The mock puts a file's name in a header of its download as it is, which
//     Node refuses for Arabic, say: the download failed. The header also has
//     the name encoded, so what does not fit is left out of the plain one.

"use strict";

const { AsyncLocalStorage } = require("node:async_hooks");
const path = require("node:path");

const [folder, port] = process.argv.slice(2);
const modules = path.join(path.resolve(folder), "node_modules");
const express = require(path.join(modules, "express"));
const { createApp, driveStore } = require(path.join(modules, "microsoft-onedrive-mock"));

// The times the request being answered gives its file.
const given = new AsyncLocalStorage();

// An upload gives them when it begins, and the file is made when it ends.
const ofUploads = new Map();

function keepTimes(name, before) {
    const original = driveStore[name];
    driveStore[name] = function (...args) {
        const item = original.apply(this, args);
        const times = given.getStore() ?? before(args);
        if (times?.createdDateTime) item.createdDateTime = times.createdDateTime;
        if (times?.lastModifiedDateTime) item.lastModifiedDateTime = times.lastModifiedDateTime;
        return item;
    };
}

keepTimes("createItem", () => undefined);
keepTimes("updateContent", () => undefined);
keepTimes("updateMetadata", ([item]) => item);

const createUploadSession = driveStore.createUploadSession;
driveStore.createUploadSession = function (...args) {
    const session = createUploadSession.apply(this, args);
    ofUploads.set(uploadOf(session.uploadUrl), given.getStore());
    return session;
};

function uploadOf(url) {
    return /\/upload-sessions\/([^/?]+)/.exec(url)?.[1];
}

const server = express();
server.disable("x-powered-by");
server.use((request, response, next) => {
    request.url = request.url
        .replace(/^\/v1\.0\/drives\/[^/]+\/(?=root|items)/, "/v1.0/me/drive/")
        .replace(/^(\/v1\.0\/me\/drive\/items\/[^/:?]+):\/(?=\?|$)/, "$1");
    next();
});
server.use((request, response, next) => {
    const setHeader = response.setHeader;
    response.setHeader = function (name, value) {
        return setHeader.call(this, name, typeof value === "string" ? value.replace(/[^\t\x20-\x7e]/g, "_") : value);
    };
    next();
});
server.use(express.json({
    type: (request) => request.method === "PATCH" || /\/createUploadSession(\?|$)/.test(request.url),
}));
server.use((request, response, next) => {
    const times = ofUploads.get(uploadOf(request.url)) ?? request.body?.item?.fileSystemInfo ?? request.body?.fileSystemInfo;
    given.run(times, next);
});
server.use(createApp());

server.listen(Number(port), "127.0.0.1", () => {
    const { version } = require(path.join(modules, "microsoft-onedrive-mock", "package.json"));
    console.log(`microsoft-onedrive-mock ${version} on Node ${process.version}, at http://127.0.0.1:${port}/`);
});
