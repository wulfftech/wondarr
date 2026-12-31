# A throwaway Samba domain for scripts/ad-lab.sh. Never part of Wondarr's image.
FROM ubuntu:26.04
RUN apt-get update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        samba-ad-dc samba-ad-provision winbind ldb-tools python3-samba dnsutils \
    && rm -rf /var/lib/apt/lists/* /etc/samba/smb.conf
COPY domain.sh /domain.sh
CMD ["bash", "/domain.sh"]
