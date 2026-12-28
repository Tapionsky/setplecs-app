# Setplecs lab · SSH/SFTP test server (development only).
FROM debian:trixie-slim
ARG SFTP=1
ENV DEBIAN_FRONTEND=noninteractive LANG=C.UTF-8
RUN apt-get update \
 && apt-get install -y --no-install-recommends openssh-server libpam-google-authenticator vim-tiny htop less procps ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /run/sshd \
 && rm -f /etc/ssh/ssh_host_* && ssh-keygen -A \
 && echo 'LANG=C.UTF-8' > /etc/environment

COPY sshd_config /etc/ssh/sshd_config
COPY rotate-hostkeys /usr/local/bin/rotate-hostkeys
COPY authorized_keys /tmp/authorized_keys
RUN chmod 755 /usr/local/bin/rotate-hostkeys \
 && if [ "$SFTP" = "1" ]; then echo 'Subsystem sftp internal-sftp' >> /etc/ssh/sshd_config; fi \
 && sed -i 's/^@include common-auth/@include common-auth\nauth required pam_google_authenticator.so nullok/' /etc/pam.d/sshd \
 # Main user: password or protected key
 && useradd -m -s /bin/bash setplecs && echo 'setplecs:SetplecsLab-2026' | chpasswd \
 && install -d -m 700 -o setplecs -g setplecs /home/setplecs/.ssh \
 && install -m 600 -o setplecs -g setplecs /tmp/authorized_keys /home/setplecs/.ssh/authorized_keys \
 # User with an interactive challenge: password + TOTP code (known test secret)
 && useradd -m -s /bin/bash mfa && echo 'mfa:SetplecsMfa-2026' | chpasswd \
 && printf 'JBSWY3DPEHPK3PXP\n" RATE_LIMIT 30 30\n" WINDOW_SIZE 17\n" TOTP_AUTH\n11112222\n33334444\n' > /home/mfa/.google_authenticator \
 && chown mfa:mfa /home/mfa/.google_authenticator && chmod 600 /home/mfa/.google_authenticator

# Known files for the SFTP tests (the hashes are in ~/data/SHA256SUMS)
RUN su setplecs -c 'set -e; cd ~; mkdir -p data/backups data/scripts "data/folder with spaces"; \
    printf "customer;site;name;host;protocol;port;user;environment\nDemo;Main;srv-linux-01;10.20.1.12;SSH;22;admin;Production\n" > data/inventory.csv; \
    printf "UTF-8 test: ñandú, café, €, 漢字\n" > "data/test report ñ €.txt"; \
    printf "#!/bin/sh\necho hello\n" > data/scripts/hello.sh; chmod 755 data/scripts/hello.sh; \
    head -c 25000000 /dev/urandom > data/large-25MB.bin; \
    ln -s .. data/loop; ln -s /etc/hostname data/link-hostname; \
    touch data/.hidden; \
    cd data && sha256sum inventory.csv "test report ñ €.txt" large-25MB.bin > SHA256SUMS'

EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
