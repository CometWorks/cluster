//! cluster-storage: the cluster's shared storage service (SE-2282, Docs/Gateway/SharedStorage.md).
//! Plugin records and blobs live as plain files on the main host; nodes on every host reach them
//! over one TCP API built for a slow region link: conditional writes instead of lock files,
//! listings from an index, streamed blobs.

pub mod client;
pub mod registry;
pub mod server;
pub mod store;
pub mod wire;
